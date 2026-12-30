using Elements.Assets;

using FrooxEngine.UIX;

using Renderite.Shared;

namespace ProtoFluxOverhaul;

public sealed class WiresModule : IPfoModule {
	public PfoFeatures Feature => PfoFeatures.Wires;

	public void Initialize() {
		ModulePatches.PatchEach(this);
		ToolFeedback.WireConnected = WireStyle.Connected;
		FavoriteTemplates.OnChange(TemplateKind.Wire, WireStyle.FavoriteChanged);
		FavoriteTemplates.OnChange(TemplateKind.Connector, static world => ConnectorStyle.Restyle(world));
		// Nodes applies the new row heights first. Refit their connectors on the following update.
		FavoriteTemplates.OnChange(TemplateKind.Node, static world => world.RunInUpdates(1, () => ConnectorStyle.Restyle(world, here: true)));
	}

	public void ConfigurationChanged(Setting setting) {
		bool scrolling = setting == ENABLED || setting == SCROLL_SPEED || setting == SCROLL_REPEAT;
		bool styling = setting == ENABLED || setting == CONNECTOR_HEIGHT;
		if (!scrolling && !styling) return;
		bool track = setting == ENABLED && Config.GetValue(ENABLED);
		LiveWorlds.ForEach(world => {
			if (scrolling) ScrollingMaterials.Refresh(world);
			// Wires take their thickness from the connectors, so the connectors go first.
			if (styling) {
				ConnectorStyle.Restyle(world);
				WireStyle.Restyle(world);
			}
			if (setting == ENABLED) {
				if (track) WireStyle.Track(world);
				WireShape.Rebuild(world);
			}
		}, immediately: true);
	}
}

// The node owner keeps width and flip drivers on the connector so they survive reconnections.
internal static class WireStyle {
	private const string SlotName = "PFO_WireOverhaul";

	private sealed class WireState {
		// Null on wires another user styles.
		internal MeshRenderer Renderer;
		// Strip is the engine's mesh. Mesh is what the renderer draws, the strip or the template's mesh following it.
		internal StripeWireMesh Strip;
		internal IAssetProvider<Mesh> Mesh;
		// Save the renderer's actual values, including custom materials and mesh settings.
		internal IAssetProvider<Material> OriginalMaterial;
		internal IAssetProvider<Mesh> OriginalMesh;
		internal ColorProfile OriginalProfile;
		internal int OriginalSteps;
		internal LoadedTemplate Template;
		internal bool Styled => Template != null;
		internal float Width, FullWidth;
		internal RectTransform Connector, Far;
		// A remote owner can be the node builder or the wire point allocator. Recheck when they leave.
		internal User Owner;
		internal ISyncRef Edit;
		internal Slot Drivers;
		// The components in Drivers that drive this wire. Another wire styled on the same connector can take them.
		internal Component[] Drives = [];
		internal IAssetProvider<Material> Material;
		internal ILinkRef Link;
		internal Slot ConnectPoint;
	}

	private static readonly ConditionalWeakTable<ProtoFluxWireManager, WireState> States = new();

	// Any peer can allocate the wire manager. Only the tool that connected this port gets to
	// style a new wire on a saved or vanilla node. The next edit cancels that permission.
	private sealed record WireEdit(RefID Visual, IWorldElement Target);
	private static readonly ConditionalWeakTable<ISyncRef, WireEdit> Edits = new();

	internal static void Connected(ProtoFluxNode node, ISyncRef field) {
		if (field.IsDriven || field.Target is not (INodeOutput or INodeOperation) || node.GetVisual() is not { } visual ||
			Permissions.HasPermission(visual) || !Available(visual)) return;
		var edit = new WireEdit(visual.ReferenceID, field.Target);
		if (Edits.TryAdd(field, edit)) field.Changed += Revoke;
		else Edits.AddOrUpdate(field, edit);
	}

	private static bool Available(ProtoFluxNodeVisual visual) =>
		visual.Slot.GetAllocatingUser() is { IsLocalUser: false } owner &&
		(owner.HeadDevice == HeadOutputDevice.Headless || (!StyleTag.Has(visual.Slot) && !SharedAssets.HasUserSlot(owner))) &&
		visual.LocalUser?.CanEnableEditMode() == true && visual.World.CanSpawnObjects() &&
		!Busy(visual) && !FavoriteTemplates.InTemplate(visual.Slot);

	private static bool Busy(ProtoFluxNodeVisual visual) =>
		visual.IsSelected.Value || visual.Slot.Parent?.GetComponent<Grabbable>() is { IsGrabbed: true } ||
		visual.Slot.FindChild(static s => s.Name == "TempWire" && s.GetAllocatingUser() is not { IsLocalUser: true }) != null;

	private static void Revoke(IChangeable member) {
		var field = (ISyncRef)member;
		if (Current(field)) return;
		Forget(field);
	}

	private static void Forget(ISyncRef field) {
		if (Edits.Remove(field)) field.Changed -= Revoke;
	}

	private static bool Current(ISyncRef field, Component owner = null) =>
		field is { IsDriven: false, IsRemoved: false } && Edits.TryGetValue(field, out var edit) &&
		edit.Target == field.Target && (owner == null || edit.Visual == owner.ReferenceID);

	private static ISyncRef Connection(ProtoFluxWireManager wire) => wire.Slot.Parent?.GetComponent<ProtoFluxElementProxy>() switch {
		ProtoFluxInputProxy input => input.NodeInput.Target,
		ProtoFluxImpulseProxy impulse => impulse.NodeImpulse.Target,
		_ => null
	};

	// Wires created while the mod was off were never tracked. Marking them changed makes ChangesPatch pick them up.
	internal static void Track(World world) => world.RootSlot.ForeachComponentInChildren<ProtoFluxWireManager>(static wire => wire.MarkChangeDirty());

	internal static void FavoriteChanged(World world) {
		Restyle(world);
		if (world.HostUser?.HeadDevice != HeadOutputDevice.Headless || world.LocalUser == null ||
			FavoriteTemplates.Get(world, TemplateKind.Wire) is not { } template) return;
		// Let an earlier builder's repair arrive before looking for missing drivers.
		world.RunInSeconds(.25f * world.LocalUser.AllocationID, () => {
			try {
				if (Config.GetValue(ENABLED) && world.LocalUser?.CanEnableEditMode() == true && world.CanSpawnObjects() &&
					FavoriteTemplates.Get(world, TemplateKind.Wire) == template && SharedAssets.InOwnBlock(world, "wire animation"))
					RestoreScrolling(world, template);
			} catch (Exception e) { Logger.Error("Failed to restore saved wire animation", e); }
		});
	}

	// Older saves kept only the material. Repair it once, without replacing the texture, mesh or node.
	private static void RestoreScrolling(World world, LoadedTemplate template) {
		var host = world.HostUser;
		if (host?.HeadDevice != HeadOutputDevice.Headless || world.RootSlot.FindChild("Assets") is not { } assets) return;
		foreach (var slot in assets.Children) {
			if (slot.Name != "From Nonpersistent" && !slot.Name.EndsWith(" - Assets", StringComparison.Ordinal)) continue;
			foreach (var material in slot.GetComponents<FresnelMaterial>()) {
				if (material.GetAllocatingUser() != host || material.FarTextureOffset.IsDriven || material.NearTextureOffset.IsDriven ||
					material.HasKey("ProtoFlux_WireMaterial") || material.FarTexture.Target is not StaticTexture2D texture ||
					texture.URL.Value == null || material.NearTexture.Target != texture || !SavedWiresOnly(material, out bool output)) continue;
				string prefix = output ? "PFO_WireMaterial_Output_" : "PFO_WireMaterial_Input_";
				if (texture.URL.Value != template.WireStrip?.URL.Value &&
					!world.Keys.Any(k => k.Value.Target == material && k.Key.StartsWith(prefix, StringComparison.Ordinal))) continue;
				ScrollingMaterials.Restore(material, template, output);
			}
		}

		// A material can serve many wires. A single live edit rules out changing it for all of them.
		bool SavedWiresOnly(FresnelMaterial material, out bool output) {
			output = false;
			bool used = false;
			foreach (var reference in material.References) {
				if (reference.FindNearestParent<MeshRenderer>() is not { } renderer || renderer.Material != reference ||
					renderer.Material.IsDriven || renderer.Mesh.IsDriven || renderer.Slot.GetComponent<ProtoFluxWireManager>() is not { } wire ||
					wire.GetAllocatingUser() != host || !wire.IsPersistent || WireAtlas.Renderer(wire) != renderer ||
					Permissions.WireOwner(wire) is not ProtoFluxNodeVisual visual || visual.Slot.GetAllocatingUser() != host ||
					!StyleTag.Has(visual.Slot) || Busy(visual) || FavoriteTemplates.InTemplate(visual.Slot) ||
					wire.ConnectPoint.Target?.GetComponentInParents<ProtoFluxNodeVisual>() is not { } far || Busy(far) ||
					renderer.Mesh.Target is not (StripeWireMesh or TubeWireMesh) ||
					(renderer.Mesh.Target is TubeWireMesh) != (template.WireMesh is TubeWireMesh)) return false;
				bool direction = wire.Type.Value == WireType.Output;
				if (used && direction != output) return false;
				output = direction;
				used = true;
			}
			return used;
		}
	}

	internal static void Restyle(World world) {
		if (!Config.GetValue(ENABLED)) return;
		foreach (var (wire, state) in States)
			if (state.Renderer is { IsRemoved: false } && !wire.IsRemoved && wire.World == world &&
				(state.Edit == null || Current(state.Edit)) && IsRetainedWire(wire)) Style(wire, state);
	}

	private static bool IsCurrent(ProtoFluxWireManager wire, WireState state) {
		var material = state.Renderer.Material;
		return material.ActiveLink == state.Link && (state.Link != null || material.Target == state.Material)
			&& wire.ConnectPoint.Target == state.ConnectPoint && state.Renderer.Mesh.Target == state.Mesh
			&& state.FullWidth * SmallerConnectorShare(state) == state.Width && wire.Width.Value == state.Width
			&& DriversIntact(state.Drives);
	}

	private static float SmallerConnectorShare(WireState state) => Math.Min(ConnectorStyle.HeightShare(state.Connector), ConnectorStyle.HeightShare(state.Far));

	// A null entry means the engine drives the field. Only a removed driver needs repair.
	private static bool DriversIntact(Component[] drives) {
		foreach (var drive in drives)
			if (drive is { IsRemoved: true }) return false;
		return true;
	}

	// Concurrent connections share drivers and a tube. Style the retained wire and treat drags separately.
	private static bool IsRetainedWire(ProtoFluxWireManager wire) =>
		wire.Slot.Parent?.GetComponent<ProtoFluxElementProxy>()?.GetSyncMember("Wire") is not ISyncRef { Target: { } kept } || kept == wire;

	private const float EngineWidth = 32f;

	private static void Style(ProtoFluxWireManager wire, WireState state) {
		var world = wire.World;
		bool output = wire.Type.Value == WireType.Output;
		var field = state.Renderer.Material;
		// Recheck only when writing. A different editor may have claimed this node or changed the renderer.
		if (state.Edit != null && (Permissions.WireOwner(wire) is not ProtoFluxNodeVisual visual ||
			!Current(state.Edit, visual) || !Available(visual) || field.IsDriven || state.Renderer.Mesh.IsDriven ||
			field.Target != state.Material || state.Renderer.Mesh.Target != state.Mesh)) {
			Forget(state.Edit);
			return;
		}
		var drivers = wire.Slot.FindChild(IsDrivers, 0);
		var template = FavoriteTemplates.Get(world, TemplateKind.Wire);
		var favorite = output ? template?.OutputWire : template?.InputWire;
		bool styled = favorite is { IsRemoved: false };
		var strip = state.Strip;
		if (styled) {
			if (!state.Styled || field.Target != state.Material) state.OriginalMaterial = field.Target;
			if (!state.Styled) {
				state.OriginalMesh = state.Renderer.Mesh.Target;
				state.OriginalProfile = strip.Profile.Value;
				state.OriginalSteps = strip.Steps.Value;
			}
			if (!template.Animated && favorite is FresnelMaterial fresnel)
				ScrollingMaterials.Configure(fresnel, output != (template.WireMesh is TubeWireMesh));
			field.Assign(favorite);
			if (field.Target == favorite && wire.IsPersistent && wire.Slot.Parent?.GetComponent<ProtoFluxElementProxy>() != null)
				template.KeepAnimation(favorite);
			strip.Profile.Assign(ColorProfile.sRGB);
			strip.Steps.Assign(template.WireMesh is StripeWireMesh stripe ? stripe.Steps.Value : state.OriginalSteps);
		} else if (state.Styled) {
			if (field.Target == state.Material) field.Assign(state.OriginalMaterial.FilterWorldElement() ?? world.KeyOwner("ProtoFlux_WireMaterial") as IAssetProvider<Material>);
			strip.Profile.Assign(state.OriginalProfile);
			strip.Steps.Assign(state.OriginalSteps);
		}
		state.Material = field.Target;
		// Fit the thinner endpoint, including remote connectors. Dragged wires sit one level deeper under TempWire.
		var proxy = wire.Slot.GetComponentInParents<ProtoFluxElementProxy>();
		state.Connector = proxy?.Slot.GetComponent<RectTransform>();
		state.Far = wire.ConnectPoint.Target?.Parent?.GetComponent<RectTransform>();
		state.FullWidth = proxy?.WireWidth ?? EngineWidth;
		state.Width = state.FullWidth * SmallerConnectorShare(state);
		// The flip comes before the tube, which copies the strip's texture placement.
		var (scale, offset) = styled && output ? DriveFlip() : default;
		bool unflip = !styled && Own(strip.UVScale) != null && Own(strip.UVOffset) != null;
		if (styled) state.Renderer.Mesh.Assign(WireShape.Apply(wire, strip, template));
		else if (state.Styled) {
			if (state.Renderer.Mesh.Target == state.Mesh) state.Renderer.Mesh.Assign(state.OriginalMesh.FilterWorldElement() ?? strip);
			WireShape.Find(wire.Slot)?.Destroy();
			state.OriginalMesh = null;
			state.OriginalMaterial = null;
		}
		state.Mesh = state.Renderer.Mesh.Target;
		state.Template = styled ? template : null;

		// Setup writes the engine's width back on every client. A narrower width is driven on both fields.
		var width = state.Width != state.FullWidth ? AddDrivers().GetComponentOrAttach<ValueField<float>>() : null;
		if (width != null) width.Value.Value = state.Width;
		ReadOnlySpan<Component> widths = width == null ? [] : [width, Drive(wire.Width, width), Drive(state.Strip.Width0, width)];
		ReadOnlySpan<Component> flips = scale == null ? [] : [scale, (Component)scale.Source.Target.Parent, offset, (Component)offset.Source.Target.Parent];
		if (drivers != null) {
			// Collect before destroying. Removing a leftover can also run other components' cleanup.
			SlimList<Component> leftovers = default;
			foreach (var component in drivers.Components)
				if (!widths.Contains(component, null) && !flips.Contains(component, null)) leftovers.Add(component);
			foreach (var component in leftovers) component.Destroy();
			if (widths.IsEmpty && flips.IsEmpty) {
				drivers.Destroy();
				drivers = null;
			}
		}
		// A released output keeps its negative row height until Setup runs again.
		if (unflip) RestoreRow(strip);
		// The engine's own width needs no driver, because Setup writes it.
		if (width == null) {
			wire.Width.Assign(state.Width);
			state.Strip.Width0.Assign(state.Width);
		}
		state.Drivers = drivers;
		Array.Resize(ref state.Drives, widths.Length + flips.Length);
		widths.CopyTo(state.Drives);
		flips.CopyTo(state.Drives.AsSpan(widths.Length));
		state.Link = field.ActiveLink;
		state.ConnectPoint = wire.ConnectPoint.Target;

		Slot AddDrivers() => drivers ??= wire.Slot.AddSlot(SlotName);

		// Flip output rows upright. Drive both UV fields because Setup runs on every peer.
		(ValueCopy<float2>, ValueCopy<float2>) DriveFlip() {
			var (scale, offset) = (state.Strip.UVScale, state.Strip.UVOffset);
			var scaleCopy = Own(scale);
			var offsetCopy = Own(offset);
			if (scaleCopy == null || offsetCopy == null) {
				if (scale.IsDriven || offset.IsDriven) return default;
				// Setup uses positive heights. A negative height means the flip outlived its drivers.
				var (engineScale, engineOffset) = (scale.Value, offset.Value);
				bool flipped = engineScale.y < 0f;
				scaleCopy = Hold(scale, flipped ? engineScale : new float2(engineScale.x, -engineScale.y));
				offsetCopy = Hold(offset, flipped ? engineOffset : new float2(engineOffset.x, engineOffset.y + engineScale.y));
			}
			return (scaleCopy, offsetCopy);
		}

		ValueCopy<float2> Own(Sync<float2> target) =>
			target.ActiveLink is FieldDrive<float2> { Parent: ValueCopy<float2> own } && own.Slot == drivers && own.Source.Target?.Parent is ValueField<float2> ? own : null;

		ValueCopy<float2> Hold(Sync<float2> target, float2 value) {
			var held = AddDrivers().AttachComponent<ValueField<float2>>();
			held.Value.Value = value;
			// The copy only writes on its next change, and the tube reads the placement right after this.
			target.Value = value;
			return AddCopy(target, held.Value);
		}

		ValueCopy<float> Drive(Sync<float> target, ValueField<float> value) {
			if (target.ActiveLink is FieldDrive<float> { Parent: ValueCopy<float> own } && own.Slot == drivers && own.Source.Target == value.Value) return own;
			if (target.IsDriven) return null;
			return AddCopy(target, value.Value);
		}

		// DriveFrom would attach the copy to the wire. These copies live beside their held values for cleanup.
		ValueCopy<T> AddCopy<T>(Sync<T> target, Sync<T> source) {
			var copy = drivers.AttachComponent<ValueCopy<T>>();
			copy.Source.Target = source;
			copy.Target.Target = target;
			return copy;
		}
	}

	// On a guest, wait for the host to release both drives before restoring their values.
	private static void RestoreRow(StripeWireMesh strip, int tries = 600) {
		if (strip.IsRemoved || strip.UVScale.IsDriven || strip.UVOffset.IsDriven) return;
		if (!strip.UVScale.IsValid || !strip.UVOffset.IsValid) {
			if (tries > 0) strip.RunInUpdates(1, () => RestoreRow(strip, tries - 1));
			return;
		}
		var scale = strip.UVScale.Value;
		if (scale.y >= 0f) return;
		strip.UVScale.Value = new float2(scale.x, -scale.y);
		strip.UVOffset.Value += new float2(0f, scale.y);
	}

	[HarmonyPatch(typeof(ProtoFluxWireManager), "OnChanges")]
	private static class ChangesPatch {
		// This runs every update while either end of the wire moves.
		private static void Postfix(ProtoFluxWireManager __instance) {
			if (__instance.IsRemoved || !Config.GetValue(ENABLED)) return;
			try {
				if (States.TryGetValue(__instance, out var state)) {
					if (state.Renderer is { IsRemoved: false } && (state.Edit == null || Current(state.Edit))) {
						if (!IsCurrent(__instance, state) && IsRetainedWire(__instance)) Style(__instance, state);
						return;
					}
					// Reacquire a wire when its remote owner leaves or its renderer is removed.
					if (state.Renderer == null && state.Owner?.IsRemoved != true && state.ConnectPoint == __instance.ConnectPoint.Target) return;
					state.Template?.CheckAnimations();
					States.Remove(__instance);
				}
				var owner = Permissions.WireOwner(__instance);
				ISyncRef edit = null;
				if (!Permissions.HasPermission(owner)) {
					edit = Connection(__instance);
					if (!Current(edit, owner)) {
						// LocalUser can still be null while a world loads.
						if (__instance.LocalUser != null) States.Add(__instance, new WireState {
							Owner = owner.Slot.GetAllocatingUser(), ConnectPoint = __instance.ConnectPoint.Target
						});
						return;
					}
				}
				// Left for now. OnChanges runs again once the connector keeps this wire or the kept one is destroyed.
				if (!IsRetainedWire(__instance)) return;
				// These are the wire's own renderer and strip. A template's mesh sits on a child of the wire point.
				var (renderer, strip) = WireAtlas.Parts(__instance);
				if (renderer == null || strip == null) return;
				state = new WireState { Renderer = renderer, Strip = strip, Edit = edit };
				// Reconnecting can reuse the previous renderer. Only take over the stock pair.
				if (edit != null) {
					state.Material = __instance.World.KeyOwner("ProtoFlux_WireMaterial") as IAssetProvider<Material>;
					state.Mesh = strip;
				}
				States.Add(__instance, state);
				Style(__instance, state);
			} catch (Exception e) {
				Logger.Error("Failed to style wire", e);
			}
		}
	}

	private static bool HasWire(Slot wirePoint) => wirePoint.GetComponent<ProtoFluxWireManager>(static wire => !wire.IsRemoved) != null;

	// Any modded client can reclaim styles abandoned by a departed user or loaded by a headless host.
	private static bool Unattended(Slot slot) =>
		slot.GetAllocatingUser() is not { } owner || owner.IsLocalUser || owner.HeadDevice == HeadOutputDevice.Headless;

	[HarmonyPatch(typeof(ProtoFluxWireManager), "OnDestroy")]
	private static class DestroyPatch {
		// The wire point survives a disconnect. Clear its drivers before reusing it.
		private static void Postfix(ProtoFluxWireManager __instance) {
			try {
				var wirePoint = __instance.Slot;
				States.TryGetValue(__instance, out var state);
				state?.Template?.CheckAnimations();
				if (wirePoint.IsRemoved) return;
				if (HasWire(wirePoint)) {
					// A transient wire may have taken the surviving wire's drivers or tube.
					foreach (var wire in wirePoint.GetComponents<ProtoFluxWireManager>()) {
						if (!wire.IsRemoved) wire.MarkChangeDirty();
					}
					return;
				}
				if (state?.Renderer != null) {
					if (state.Drivers is { IsRemoved: false } drivers) drivers.Destroy();
					// A wire point keeps its child when the wire is cut.
					WireShape.Find(wirePoint)?.Destroy();
					return;
				}
				if (!Config.GetValue(ENABLED)) return;
				// A styler who is here and connects again in this update reuses the drivers, so this waits an update.
				wirePoint.RunInUpdates(1, () => {
					if (wirePoint.IsRemoved || HasWire(wirePoint)) return;
					wirePoint.DestroyChildren(filter: static slot => IsStyleSlot(slot) && Unattended(slot));
				});
			} catch (Exception e) {
				Logger.Error("Failed to remove wire drivers", e);
			}
		}
	}

	// Removes the drivers and template mesh of wires that went away while their styler wasn't there.
	internal static void ClearLeftover(Slot slot, bool ownsNode) {
		if (!HasWire(slot.Parent) && (ownsNode || Unattended(slot))) slot.Destroy();
	}

	// A wire point can also hold user content, including a same-named slot with a value field.
	private static bool IsDrivers(Slot slot) => slot.Name == SlotName &&
		(slot.GetComponent<ValueCopy<float2>>(HoldsValue) != null || slot.GetComponent<ValueCopy<float>>(HoldsValue) != null);

	private static bool HoldsValue<T>(ValueCopy<T> copy) => copy.Source.Target?.Parent is ValueField<T> field && field.Slot == copy.Slot;

	internal static bool IsStyleSlot(Slot slot) => WireShape.Is(slot) || IsDrivers(slot);
}

// Scroll a favorite without animation by moving its directional materials once per world.
internal static class ScrollingMaterials {
	private sealed class Animation {
		internal bool Output;
		internal float2 FarOffset;
		internal float2 NearOffset;
		internal Panner2D Panner;
		internal ValueCopy<float2> NearCopy;
	}

	private static readonly ConditionalWeakTable<FresnelMaterial, Animation> Animations = new();

	internal static void Restore(FresnelMaterial material, LoadedTemplate template, bool output) {
		if (material.Slot.GetComponent<Panner2D>(p => p.Target == material.FarTextureOffset || p.Target == material.NearTextureOffset) != null) return;
		if (!template.Animated) {
			Configure(material, output != (template.WireMesh is TubeWireMesh));
			Animations.Remove(material);
			return;
		}
		if ((output ? template.OutputWire : template.InputWire) is not FresnelMaterial source ||
			source.Slot.GetComponent<Panner2D>(p => p.Target == source.FarTextureOffset) is not { } original) return;
		var panner = material.Slot.CopyComponent(original);
		panner.Target = material.FarTextureOffset;
		material.NearTextureOffset.DriveFrom(material.FarTextureOffset);
	}

	// Panner2D retains its offset at zero speed. Reset the stopped vertical axis to its atlas row.
	private static void RestRow(Panner2D panner, float y) {
		if (panner.Speed.y == 0f && MathX.Abs(panner.Position.y - y) > 0.00001f) panner.Position = new float2(panner.Position.x, y);
	}

	internal static void Configure(FresnelMaterial material, bool output) {
		bool enabled = Config.GetValue(ENABLED);
		if (!Animations.TryGetValue(material, out var animation)) {
			animation = Adopt(material, output, enabled);
			if (animation == null) return;
		}
		var far = material.FarTextureOffset;
		var near = material.NearTextureOffset;
		if (!enabled) {
			// The entry stays in Animations, so turning the mod back on resumes this material.
			Stop(material, animation);
			return;
		}

		if (animation.Panner == null || animation.Panner.IsRemoved) {
			if (far.IsDriven) return;
			animation.Panner = material.Slot.AttachComponent<Panner2D>();
			animation.Panner.Target = far;
		}
		var panner = animation.Panner;
		if (panner.Target != far || (far.IsDriven && far.ActiveLink?.Parent != panner)) return;
		var speed = Config.GetValue(SCROLL_SPEED);
		speed = new float2(output ? speed.x : -speed.x, speed.y);
		if (!panner.Speed.Equals(speed)) panner.Speed = speed;
		RestRow(panner, animation.FarOffset.y);
		// Not compared first: Panner2D stores a zero interval as float.MaxValue, and it drops an unchanged write itself.
		panner.Repeat = Config.GetValue(SCROLL_REPEAT);

		if (animation.NearCopy == null || animation.NearCopy.IsRemoved) {
			if (near.IsDriven) return;
			animation.NearCopy = near.DriveFrom(far);
		}
	}

	// Takes over a panner and copy saved with the material. Offsets that something else drives are left alone.
	private static Animation Adopt(FresnelMaterial material, bool output, bool enabled) {
		var far = material.FarTextureOffset;
		var near = material.NearTextureOffset;
		var panner = material.Slot.GetComponent<Panner2D>(candidate => candidate.Target == far);
		var copy = material.Slot.GetComponent<ValueCopy<float2>>(candidate => candidate.Source.Target == far && candidate.Target.Target == near);
		if ((far.IsDriven && far.ActiveLink?.Parent != panner) || (near.IsDriven && near.ActiveLink != copy?.Target)) return null;
		if (!enabled && panner == null && copy == null) return null;
		var animation = new Animation { Output = output, FarOffset = far.Value, NearOffset = near.Value, Panner = panner, NearCopy = copy };
		Animations.Add(material, animation);
		return animation;
	}

	internal static void Refresh(World world) {
		foreach (var (material, animation) in Animations)
			if (!material.IsRemoved && material.World == world) Configure(material, animation.Output);
	}

	// A guest must wait for the host to resync both released fields before writing rest offsets.
	private static void Stop(FresnelMaterial material, Animation animation) {
		bool near = animation.NearCopy is { IsRemoved: false } copy && copy.Target.Target == material.NearTextureOffset;
		bool far = animation.Panner is { IsRemoved: false } panner && panner.Target == material.FarTextureOffset;
		if (near) animation.NearCopy.Destroy();
		if (far) animation.Panner.Destroy();
		if (near || far) Rest(material, animation, near, far, 600);
	}

	private static void Rest(FresnelMaterial material, Animation animation, bool near, bool far, int tries) => material.World.RunInUpdates(1, () => {
		if (material.IsRemoved) return;
		if ((near && !material.NearTextureOffset.IsValid || far && !material.FarTextureOffset.IsValid) && --tries > 0) {
			Rest(material, animation, near, far, tries);
			return;
		}
		if (near) material.NearTextureOffset.Assign(animation.NearOffset);
		if (far) material.FarTextureOffset.Assign(animation.FarOffset);
	});
}

// Keep the stock strip for grabbing and cutting. Its endpoint drives feed the mesh on every client.
internal static class WireShape {
	private const string SlotName = "Wire Mesh";

	// A user can have an unrelated tube with the same name.
	internal static bool Is(Slot slot) => slot.Name == SlotName && slot.GetComponent<WireMeshBase>() is { } mesh &&
		(slot.FindChild(AimName)?.GetComponent<LookAt>() != null || mesh.Point1.ActiveLink?.Parent is ValueCopy<float3> copy && copy.Slot == slot);

	internal static Slot Find(Slot wirePoint) => wirePoint.FindChild(Is, 0);

	private const string AimName = "Aim";
	// How far the Aim slot sits out of the node's plane, in wire units. See Apply.
	private const float AimDepth = 128f;

	// These follow the wire, so they're copied or driven from the strip instead of the template.
	internal static readonly HashSet<string> EngineMembers = new() {
		"Point0", "Point1", "Tangent0", "Tangent1", "Orientation0", "Orientation1", "Color0", "Color1", "UVScale", "UVOffset", "Profile",
		"Radius0", "Radius1"
	};

	// Mirror both tubes and connector stubs. Only wire tubes need frames calculated from the path.
	private static readonly ConditionalWeakTable<TubeWireMesh, object> Framed = new();
	private static readonly object Stub = new();
	// The builders of the tubes in Framed. MirrorPatch runs their texture halfway around and back.
	private static readonly ConditionalWeakTable<TubeBuilder, object> Mirrored = new();
	// The tube patches run on every tube update, so each logs only its first failure.
	private static int markFailed, frameFailed, capFailed;

	// Returns the mesh the wire's renderer should draw: the strip itself, or the template's mesh following it.
	internal static WireMeshBase Apply(ProtoFluxWireManager wire, StripeWireMesh strip, LoadedTemplate template) {
		var shape = template?.WireMesh;
		var slot = Find(wire.Slot);
		if (shape == null || shape is StripeWireMesh) {
			slot?.Destroy();
			return strip;
		}
		var mesh = slot?.GetComponent(shape.GetType()) as WireMeshBase;
		var aim = slot?.FindChild(AimName)?.GetComponent<LookAt>();
		if (mesh == null || aim == null || !Follow(mesh.Point1, strip.Point1) || !Follow(mesh.Tangent1, strip.Tangent1)
			|| !Follow(mesh.Color0, strip.Color0) || !Follow(mesh.Color1, strip.Color1)) {
			slot?.Destroy();
			(mesh, aim) = Build(wire.Slot.AddSlot(SlotName), shape.GetType(), strip);
		}
		StyleCopy.Values(shape, mesh, template, static (_, name) => EngineMembers.Contains(name));
		if (mesh is TubeWireMesh tube) {
			// Each radius is half the width of the same end, even when the far node is scaled.
			Halve(mesh.Slot, strip.Width0, tube.Radius0);
			Halve(mesh.Slot, strip.Width1, tube.Radius1);
		}
		// ProtoFluxWireManager.Setup sets these once per wire, so they're copied and not driven.
		mesh.Point0.Assign(strip.Point0.Value);
		mesh.Tangent0.Assign(strip.Tangent0.Value);
		// The tube repeats once per circumference and faces the other way.
		mesh.UVScale.Assign(mesh is TubeWireMesh ? strip.UVScale.Value * new float2(-MathX.PI, 1f) : strip.UVScale.Value);
		mesh.UVOffset.Assign(strip.UVOffset.Value);
		mesh.Profile.Assign(strip.Profile.Value);
		// Aim off the node plane so the roll axis stays defined through bends.
		aim.Target.Assign(wire.ConnectPoint.Target);
		aim.Slot.LocalPosition = new float3(0f, 0f, AimDepth);
		aim.Up.Assign(strip.Tangent0.Value.Normalized);
		return mesh;
	}

	private static (WireMeshBase, LookAt) Build(Slot slot, Type type, StripeWireMesh strip) {
		var mesh = (WireMeshBase)slot.AttachComponent(type);
		// A custom mesh can attach its own copies. A fresh stock tube has only the mesh itself.
		bool searchForCopies = slot.ComponentCount > 1;
		// Follow the stock strip for endpoint movement and color changes on every client.
		Copy(mesh.Point1, strip.Point1);
		Copy(mesh.Tangent1, strip.Tangent1);
		Copy(mesh.Color0, strip.Color0);
		Copy(mesh.Color1, strip.Color1);
		// Point the tube ends at one another so their rings lie across the wire.
		var aim = slot.AddSlot(AimName);
		var look = aim.AttachComponent<LookAt>();
		Copy(mesh.Orientation0, aim.Rotation_Field);
		Copy(mesh.Orientation1, aim.Rotation_Field);
		return (mesh, look);

		void Copy<T>(Sync<T> target, Sync<T> source) => target.DriveFrom(source, searchForDuplicate: searchForCopies);
	}

	// A retained mesh must follow the replacement strip on both ends.
	private static bool Follow<T>(Sync<T> target, Sync<T> source) {
		if (target.ActiveLink?.Parent is not ValueCopy<T> copy || target.Parent is not WireMeshBase mesh || copy.Slot != mesh.Slot) return false;
		copy.Source.Assign(source);
		return true;
	}

	private static void Halve(Slot slot, IValue<float> width, Sync<float> radius) {
		if (radius.IsDriven) {
			if (radius.ActiveLink?.Parent is LinearMapper1D existing && existing.Slot == slot) existing.Source.Assign(width);
			return;
		}
		var mapper = slot.AttachComponent<LinearMapper1D>();
		mapper.Clamp.Value = false;
		mapper.AllowReverseMapping.Value = false;
		mapper.TargetMax.Value = 0.5f;
		mapper.Source.Target = width;
		mapper.Target.Target = radius;
	}

	// Rebuilds every wire tube and connector stub, so framing and mirroring follow the mod being turned on or off.
	internal static void Rebuild(World world) => world.RootSlot.ForeachComponentInChildren<TubeWireMesh>(static tube => {
		if (tube.Slot.Name is SlotName or ConnectorMesh.SlotName) tube.MarkChangeDirty();
	});

	// Records in Framed which tubes this client frames and mirrors: a wire's tube, or a connector stub.
	[HarmonyPatch(typeof(TubeWireMesh), "PrepareAssetUpdateData")]
	private static class MarkPatch {
		// This runs on the world thread, before the mesh is built on a worker.
		private static void Postfix(TubeWireMesh __instance) {
			try {
				var slot = __instance.Slot;
				if (!Config.GetValue(ENABLED)) Framed.Remove(__instance);
				else if (Is(slot) && slot.Parent?.GetComponent<ProtoFluxWireManager>() != null) Framed.AddOrUpdate(__instance, null);
				else if (slot.Name == ConnectorMesh.SlotName && slot.Parent?.Parent?.GetComponent<ProtoFluxElementProxy>() != null) Framed.AddOrUpdate(__instance, Stub);
				else Framed.Remove(__instance);
			} catch (Exception e) {
				Logger.ErrorOnce(ref markFailed, "Failed to mark a wire tube", e);
			}
		}
	}

	// Use the path tangent to keep rings round in bends. Stock viewers use the synchronized endpoint
	// orientations.
	[HarmonyPatch(typeof(TubeWireMesh), "FinishUpdate")]
	private static class FramePatch {
		private static void Prefix(TubeWireMesh __instance, TubeBuilder ___builder) {
			try {
				if (___builder == null) return;
				if (Framed.TryGetValue(__instance, out var mark)) {
					if (mark != Stub) Frame(___builder);
					Mirrored.AddOrUpdate(___builder, null);
				} else {
					Mirrored.Remove(___builder);
				}
			} catch (Exception e) {
				Logger.ErrorOnce(ref frameFailed, "Failed to frame a wire tube", e);
			}
		}

		// Transport the previous up vector along the curve to prevent ring flips. A stub already faces its
		// viewer.
		private static void Frame(TubeBuilder builder) {
			int count = builder.SegmentCount;
			if (count < 2) return;
			var up = float3.Forward;
			var previous = float3.Zero;
			for (int i = 0; i < count; i++) {
				var direction = builder[Math.Min(i + 1, count - 1)].Position - builder[Math.Max(i - 1, 0)].Position;
				float length = direction.Magnitude;
				direction = length > 0f ? direction * (1f / length) : previous;
				if (direction == float3.Zero) continue;
				if (previous != float3.Zero) up = floatQ.FromToRotation(in previous, in direction) * up;
				up -= direction * MathX.Dot(in up, in direction);
				// A first ring that heads straight out of the node can take any up across it.
				up = up.GetNormalized(out float upLength);
				if (upLength < 0.001f) up = MathX.Cross(in direction, MathX.Abs(direction.x) < 0.9f ? float3.Right : float3.Up).Normalized;
				builder[i].Rotation = floatQ.LookRotation(in direction, in up);
				previous = direction;
			}
		}
	}

	// Map one full pattern onto the front half and mirror it on the back. The builder resets UVs on each
	// update.
	[HarmonyPatch(typeof(Segment), "UpdateVertexUVs")]
	private static class MirrorPatch {
		private static void Postfix(SegmentedBuilder ___builder, VertexCollection ___ConnectAtVertices, VertexCollection ___ConnectToVertices) {
			// TubeWireMesh swaps UVs, so the second coordinate is the one that goes around.
			if (___builder is not TubeBuilder { SwapUV: true } tube || !Mirrored.TryGetValue(tube, out _)) return;
			var vertices = ___ConnectAtVertices ?? ___ConnectToVertices;
			float scale = tube.UVScale.y;
			float offset = tube.UVOffset.y;
			if (vertices == null || scale == 0f) return;
			// UpdateVertexUVs just wrote the same UV to both sides of a flat-shaded ring.
			var other = ReferenceEquals(vertices, ___ConnectToVertices) ? null : ___ConnectToVertices;
			// It turns at the point nearest halfway around, so an odd number of sides still reaches the row's far edge.
			float half = (tube.Points / 2) / (float)tube.Points;
			for (int i = 0; i < vertices.Count; i++) {
				ref var uv = ref vertices[i].UV0Unsafe;
				float round = (uv.y - offset) / scale;
				uv = new float2(uv.x, offset + (round <= half ? round / half : (1f - round) / (1f - half)) * scale);
				if (other != null) other[i].UV0Unsafe = uv;
			}
		}
	}

	// After the generic builder runs, sample each cap from the center of the correct atlas row. The stock
	// corner UV can be transparent.
	[HarmonyPatch(typeof(TubeWireMesh), "FinishUpdate")]
	private static class CapPatch {
		private static readonly AccessTools.FieldRef<SegmentedBuilder<TubeSegment>, int> Begin = AccessTools.FieldRefAccess<SegmentedBuilder<TubeSegment>, int>("_beginCapVertOffset");
		private static readonly AccessTools.FieldRef<SegmentedBuilder<TubeSegment>, int> End = AccessTools.FieldRefAccess<SegmentedBuilder<TubeSegment>, int>("_endCapVertOffset");

		// Resolve private fields before patching. If they change, keep stock caps instead of failing every update.
		private static bool Prepare() => Begin != null && End != null;

		private static void Postfix(TubeBuilder ___builder) {
			try {
				var tube = ___builder;
				if (tube is not { SwapUV: true, EndsType: SegmentedBuilder.Ends.Capped } || tube.SegmentCount < 2 || !Mirrored.TryGetValue(tube, out _)) return;
				Cap(tube, Begin(tube), tube.GetSegment(0));
				Cap(tube, End(tube), tube.GetSegment(tube.SegmentCount - 1));
			} catch (Exception e) {
				Logger.ErrorOnce(ref capFailed, "Failed to cap a wire tube", e);
			}
		}

		// The end ring's position along the wire, as Segment.UpdateVertexUVs computes it, and halfway around.
		private static void Cap(TubeBuilder tube, int offset, Segment segment) {
			var uv = new float2(segment.VCoordinate * tube.UVScale.x + tube.UVOffset.x, tube.UVOffset.y + tube.UVScale.y * 0.5f);
			for (int i = 0; i < tube.Points; i++) tube.AllVertices.UV0s[offset + i] = uv;
		}
	}
}
