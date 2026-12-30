using Elements.Assets;

using FrooxEngine.UIX;

using Renderite.Shared;

using SelectionList = FrooxEngine.SyncRefList<FrooxEngine.ProtoFlux.ProtoFluxNodeVisual>;

namespace ProtoFluxOverhaul;

// A template can cover the stock background. A stock driver tints a separate wash
// so selection remains visible on every client.
internal static class SelectionTint {
	internal const string Name = "PFO Selection";
	internal static readonly colorX Selected = new(0f, 1f, 1f, 0.3f);

	internal static void Apply(ProtoFluxNodeVisual visual) {
		var root = visual.Slot;
		root.FindChild(child => child.Name == Name && child.GetComponent<ValueCopy<bool>>()?.Source.Target == visual.IsSelected, 0)?.Destroy();
		var slot = root.AddSlot(Name, persistent: false);
		StyleJournal.Added(slot);
		// Drawn last, over the shell and everything in it, and left out of the node's layout.
		var rect = slot.AttachComponent<RectTransform>();
		rect.AnchorMin.Value = float2.Zero;
		rect.AnchorMax.Value = float2.One;
		slot.AttachComponent<IgnoreLayout>();
		var image = slot.AttachComponent<Image>();
		image.Tint.Value = colorX.Clear;
		var driver = slot.AttachComponent<BooleanValueDriver<colorX>>();
		driver.FalseValue.Value = colorX.Clear;
		driver.TrueValue.Value = Selected;
		driver.TargetField.Target = image.Tint;
		driver.State.DriveFrom(visual.IsSelected, searchForDuplicate: false);
	}
}

// Stock drivers show the cyan overlay while either endpoint is selected, even on unmodded clients.
internal static class WireSelectionTint {
	internal const string Name = "PFO Wire Selection";
	private static bool SelectedHere(ProtoFluxNodeVisual visual) =>
		visual.IsSelected.Value && SelectionBox.SelectedHere(visual);

	private static bool IsOverlay(Slot slot) => slot.Name == Name &&
		slot.GetComponent<MultiBoolConditionDriver>() is { Conditions.Count: 2 } driver &&
		slot.GetComponent<MeshRenderer>() is { } renderer && driver.Target.Target == renderer.EnabledField &&
		renderer.Materials.GetOrNull(0) is UnlitMaterial material && material.Slot == slot;

	private static void Apply(ProtoFluxWireManager wire, bool selecting) {
		var slot = wire.Slot;
		var near = slot.GetComponentInParents<ProtoFluxNodeVisual>();
		var far = wire.ConnectPoint.Target?.GetComponentInParents<ProtoFluxNodeVisual>();
		if (near == null || far == null) return;
		bool selected = SelectedHere(near) || SelectedHere(far);
		if (selecting && !selected) return;
		var overlay = slot.FindChild(IsOverlay, 0);
		// Setup runs on every peer. A single client owns the shared mask and its drivers.
		if (overlay == null ? !selected : overlay.ReferenceID.User != wire.LocalUser?.AllocationID && overlay.GetAllocatingUser() != null) return;
		if (WireAtlas.Renderer(wire) is not { } wireRenderer) return;

		MeshRenderer renderer;
		MultiBoolConditionDriver driver;
		if (overlay == null) {
			overlay = slot.AddSlot(Name, persistent: false);
			if (wire.World.Session != null) overlay.DestroyWhenUserLeaves(wire.LocalUser);
			var material = WireAtlas.Overlay(overlay, selection: true);
			material.TintColor.Value = SelectionTint.Selected;
			material.MaskMode.Value = MaskTextureMode.MultiplyAlpha;
			renderer = overlay.AttachComponent<MeshRenderer>();
			renderer.Materials.Add(material);
			driver = overlay.AttachComponent<MultiBoolConditionDriver>();
			driver.Mode.Value = MultiBoolConditionDriver.ConditionMode.Any;
			driver.Conditions.Add();
			driver.Conditions.Add();
			driver.Target.Target = renderer.EnabledField;
		} else {
			renderer = overlay.GetComponent<MeshRenderer>();
			driver = overlay.GetComponent<MultiBoolConditionDriver>();
		}
		driver.Conditions[0].Field.Assign(near.IsSelected);
		driver.Conditions[1].Field.Assign(far.IsSelected);
		// A cut destroys the original renderer, but its connector can keep the overlay.
		var mesh = overlay.GetComponentOrAttach<ReferenceCopy<IAssetProvider<Mesh>>>();
		if (Watched.TryAdd(renderer, null)) {
			renderer.Mesh.Changed += Refit;
			renderer.EnabledField.Changed += Refit;
		}
		if (Watched.TryAdd(wireRenderer, null)) wireRenderer.Material.Changed += MaterialChanged;
		FadeEnds(renderer, (UnlitMaterial)renderer.Material.Target, wireRenderer);
		mesh.Source.Assign(wireRenderer.Mesh);
		mesh.Target.Assign(renderer.Mesh);
		FollowShape(renderer, wireRenderer);
	}

	private static readonly ConditionalWeakTable<MeshRenderer, object> Watched = new();

	// Setup runs before the styler replaces the stock material. Follow subsequent
	// template changes too, without polling every selected wire during a drag.
	private static void MaterialChanged(IChangeable field) {
		if (((ISyncMember)field).Parent is not SyncAssetList<Material> { Parent: MeshRenderer { IsRemoved: false } wire }) return;
		// The sender's material can arrive inside DecodeDelta.
		wire.World.RunSynchronously(() => {
			if (wire.IsRemoved) return;
			var overlay = wire.Slot.FindChild(IsOverlay, 0);
			if (overlay?.GetComponent<ReferenceCopy<IAssetProvider<Mesh>>>()?.Source.Target == wire.Mesh &&
				overlay.GetComponent<MeshRenderer>() is { } renderer && Watched.TryGetValue(renderer, out _))
				FollowShape(renderer, wire);
		}, immediatellyIfPossible: true);
	}

	// The connector already has the wire's endpoint color. Let it show through at
	// each join and blend the selection into the middle of the wire.
	private static void FadeEnds(MeshRenderer renderer, UnlitMaterial material, MeshRenderer wire) {
		if (material.Texture.Target == null) {
			material.RenderQueue.Assign(WireAtlas.SelectionQueue);
			var fade = SharedAssets.GetShared<GradientStripTexture>(wire.World, "PFO_WireSelectionFade", "Materials", out bool setup);
			if (setup) {
				fade.Mipmaps.Value = false;
				fade.SetupGradientFromTo(colorX.White.SetA(0), colorX.White.SetA(0));
				fade.Gradient.InsertKey(0.02f, colorX.White.SetA(0));
				fade.Gradient.InsertKey(0.12f, colorX.White);
				fade.Gradient.InsertKey(0.88f, colorX.White);
				fade.Gradient.InsertKey(0.98f, colorX.White.SetA(0));
			}
			material.Texture.Assign(fade);
		}
		if (renderer.Enabled && !renderer.Mesh.ListenToAssetUpdates) renderer.Mesh.ListenToAssetUpdates = true;
		Fit(material, wire.Mesh.Target);
	}

	private static void Refit(IChangeable field) {
		if (((ISyncMember)field).Parent is not MeshRenderer { IsRemoved: false } renderer) return;
		if (renderer.Mesh.ListenToAssetUpdates != renderer.Enabled) renderer.Mesh.ListenToAssetUpdates = renderer.Enabled;
		if (renderer.Enabled && renderer.Materials.GetOrNull(0) is UnlitMaterial material) Fit(material, renderer.Mesh.Target);
	}

	private static void Fit(UnlitMaterial material, IAssetProvider<Mesh> mesh) {
		if (mesh is not WireMeshBase wire || !WireAtlas.TryGetSpan(wire, out float start, out float span)) return;
		// The clear ends absorb small movements without sending texture edits.
		float scale = material.TextureScale.Value.x;
		float left = start * scale + material.TextureOffset.Value.x;
		if (Math.Abs(left) < 0.01f && Math.Abs(left + span * scale - 1f) < 0.01f) return;
		material.TextureScale.Assign(new float2(1f / span, 1));
		material.TextureOffset.Assign(new float2(-start / span, 0));
	}

	// Reuse the two drives on reselection and leave unrelated ValueCopys alone.
	private static readonly string[] Textures = ["MaskTexture", "Texture", "MainTexture", "NearTexture", "AlbedoTexture"];

	private static void FollowShape(MeshRenderer renderer, MeshRenderer wire) {
		var overlay = renderer.Slot;
		var material = (UnlitMaterial)renderer.Material.Target;
		var wireMaterial = wire.Material.Target;
		if (wireMaterial is FresnelMaterial { NearTexture.Target: { } near } fresnel) {
			material.MaskTexture.Assign(near);
			Follow(fresnel.NearTextureScale, material.MaskScale);
			Follow(fresnel.NearTextureOffset, material.MaskOffset);
			return;
		}
		if (wireMaterial is Worker source) {
			foreach (var name in Textures) {
				if (source.GetSyncMember(name) is not AssetRef<ITexture2D> { Target: { } texture }) continue;
				material.MaskTexture.Assign(texture);
				string prefix = name[..^"Texture".Length];
				Follow(Find("Scale"), material.MaskScale);
				Follow(Find("Offset"), material.MaskOffset);
				return;

				Sync<float2> Find(string part) =>
					(source.GetSyncMember(prefix + part) ?? source.GetSyncMember(name + part) ?? source.GetSyncMember("Texture" + part)) as Sync<float2>;
			}
		}
		material.MaskTexture.Assign(null);
		Follow(null, material.MaskScale);
		Follow(null, material.MaskOffset);

		void Follow(Sync<float2> from, Sync<float2> to) {
			if (to.ActiveLink is FieldDrive<float2> { Parent: ValueCopy<float2> copy } && copy.Slot == overlay) {
				if (from == null) copy.Destroy();
				else copy.Source.Assign(from);
			} else if (from != null && !to.IsDriven) to.DriveFrom(from, searchForDuplicate: false);
		}
	}

	// MarkSelection updates the whole group before its visuals run OnChanges. Cover all
	// selected endpoints in the first pass, including incoming wires on unselected nodes.
	private static void CoverWires(ProtoFluxNodeVisual visual) {
		if (visual.Node.Target?.Group is not { } group) {
			Cover(visual);
			return;
		}
		foreach (var node in group.Nodes) {
			if (node.IsRemoved) continue;
			var slot = node.Slot;
			for (int i = 0; i < slot.ChildrenCount; i++)
				if (slot[i].GetComponent<ProtoFluxNodeVisual>() is { } peer && peer.Node.Target == node) Cover(peer);
		}

		static void Cover(ProtoFluxNodeVisual peer) {
			if (SelectedHere(peer)) Covered.TryAdd(peer, null);
			peer.Slot.ForeachComponentInChildren<ProtoFluxWireManager>(static wire => Apply(wire, true));
		}
	}

	// Nodes this client has already covered while they stay selected.
	private static readonly ConditionalWeakTable<ProtoFluxNodeVisual, object> Covered = new();

	[HarmonyPatch(typeof(ProtoFluxWireManager), nameof(ProtoFluxWireManager.Setup))]
	private static class SetupPatch {
		private static void Postfix(ProtoFluxWireManager __instance) {
			try {
				if (Config.GetValue(ENABLED) && !__instance.Slot.IsLocalElement) Apply(__instance, false);
			} catch (Exception e) {
				Logger.Error("Failed to update a wire's selection tint", e);
			}
		}
	}

	[HarmonyPatch(typeof(ProtoFluxNodeVisual), "OnChanges")]
	private static class SelectedPatch {
		private static void Postfix(ProtoFluxNodeVisual __instance) {
			try {
				if (__instance.IsRemoved || !__instance.IsSelected.Value) {
					Covered.Remove(__instance);
					return;
				}
				if (!Config.GetValue(ENABLED) || __instance.Slot.IsLocalElement) return;
				if (!Covered.TryGetValue(__instance, out _) && SelectedHere(__instance)) CoverWires(__instance);
			} catch (Exception e) {
				Logger.Error("Failed to update node selection", e);
			}
		}
	}
}

// Only this client's tools contribute to the outline. The node's owner and its shared IsSelected flag
// cannot tell us whether we selected it, especially when two people select the same node.
internal static class SelectionBox {
	private const string Name = "PFO Selection Box";
	// Canvas units. One connector row is 32.
	private const float Margin = 20f;

	private sealed class Box {
		internal readonly HashSet<SelectionList> Tools = new();
		internal readonly List<ProtoFluxNodeVisual> Nodes = new();
		internal Slot Root;
		internal TubeBoxMesh Mesh;

		internal void Collect() {
			Nodes.Clear();
			foreach (var list in Tools) {
				int before = Nodes.Count;
				if (Permissions.IsLocalSelection(list)) {
					for (int i = 0; i < list.Count; i++) {
						var entry = list.GetElement(i);
						if (Permissions.IsLocalPick(entry) && entry.Target is { IsRemoved: false } visual) Nodes.Add(visual);
					}
				}
				if (Nodes.Count == before) Tools.Remove(list);
			}
		}
	}

	private static readonly ConditionalWeakTable<World, Box> Worlds = new();
	// Both hands can select the same node. Each list must survive the other hand clearing it.
	private static readonly ConditionalWeakTable<SelectionList, object> LocalTools = new();
	private static readonly ConditionalWeakTable<ProtoFluxNodeVisual, SyncRef<ProtoFluxNodeVisual>> Selections = new();
	private static bool Shown => Config.GetValue(ENABLED) && Config.GetValue(SELECTION_OUTLINE);

	[HarmonyPatch(typeof(ProtoFluxTool), "OnAwake")]
	private static class ToolPatch {
		private static void Postfix(ProtoFluxTool __instance, SelectionList ____selectedNodes) {
			// The overlay shader can take several frames to load on first use.
			__instance.LocalEquipped += () => {
				try {
					if (Shown && Permissions.IsLocalTool(__instance)) Prepare(__instance.World);
				} catch (Exception e) {
					Logger.Error("Failed to prepare the selection box", e);
				}
			};
			____selectedNodes.ElementsAdded += static (list, start, count) => {
				if (list is not SelectionList selection || !Permissions.IsLocalSelection(selection)) return;
				LocalTools.TryAdd(selection, null);
				for (int i = start; i < start + count; i++) {
					var entry = list[i];
					if (!Permissions.IsLocalPick(entry)) continue;
					// SyncRefList.Add creates the entry before assigning its target.
					entry.OnObjectAvailable += Remember;
					Remember(entry);
				}
			};
		}

		internal static void Remember(SyncRef<ProtoFluxNodeVisual> entry) {
			if (entry.Target is not { IsRemoved: false } visual || entry.Parent is not SelectionList list ||
				!Permissions.IsLocalSelection(list) || !Permissions.IsLocalPick(entry)) return;
			Selections.AddOrUpdate(visual, entry);
			if (Shown) Track(list);
		}
	}

	internal static bool SelectedHere(ProtoFluxNodeVisual visual) =>
		Selections.TryGetValue(visual, out var entry) && Permissions.IsLocalPick(entry) && entry.Target == visual &&
		entry.Parent is SelectionList list && Permissions.IsLocalSelection(list);

	private static void Track(SelectionList list) {
		var world = list.World;
		var box = Worlds.GetOrCreateValue(world);
		if (box.Tools.Add(list) && box.Tools.Count == 1) world.Coroutines.StartCoroutine(Animate(world, box));
	}

	internal static void Refresh(World world) {
		if (!Shown) return;
		foreach (var (list, _) in LocalTools) {
			if (list.World != world || !Permissions.IsLocalSelection(list)) continue;
			for (int i = 0; i < list.Count; i++) ToolPatch.Remember(list.GetElement(i));
		}
	}

	private static IEnumerator<Context> Animate(World world, Box box) {
		while (box.Tools.Count > 0) {
			yield return Context.WaitForNextUpdate();
			if (world.IsDestroyed || world.IsDisposed) yield break;
			try {
				if (!Shown) box.Tools.Clear();
				box.Collect();
				if (box.Nodes.Count == 0) {
					if (box.Root is { IsRemoved: false }) box.Root.ActiveSelf = false;
					yield break;
				}
				if (box.Root is not { IsRemoved: false }) Prepare(world);
				Place(box);
			} catch (Exception e) {
				if (box.Root is { IsRemoved: false }) box.Root.ActiveSelf = false;
				box.Tools.Clear();
				box.Nodes.Clear();
				Logger.Error("Failed to update the selection box", e);
			}
		}
	}

	private static void Prepare(World world) {
		var box = Worlds.GetOrCreateValue(world);
		if (box.Root is { IsRemoved: false }) return;
		var root = world.AddLocalSlot(Name);
		root.ActiveSelf = false;
		try {
			box.Mesh = AttachOutline(root);
			box.Root = root;
		} catch {
			root.Destroy();
			throw;
		}
	}

	// Use the Dev Tool's bounds without its transform handles, anchors or links to the selected slots.
	private static TubeBoxMesh AttachOutline(Slot root) {
		var model = root.AttachMesh<TubeBoxMesh, OverlayFresnelMaterial>();
		model.renderer.ShadowCastMode.Value = ShadowCastMode.Off;
		model.renderer.MotionVectorMode.Value = MotionVectorMode.Camera;
		model.mesh.SegmentPoints.Value = 4;
		model.mesh.TubeRadius.Value = 2f;
		model.mesh.UVScale.Value = float2.One * 0.5f;

		// SlotGizmo uses a shared texture provider. Keep ours local along with the mesh and animation.
		var stripe = root.AttachTexture(OfficialAssets.Common.Misc.TransparentStripe);
		stripe.FilterMode.Value = TextureFilterMode.Anisotropic;
		var material = model.material;
		material.SetTexture(stripe);
		GizmoHelper.SetupMaterial(material, colorX.Cyan);
		var offset = root.AttachComponent<ValueMultiDriver<float2>>();
		offset.Drives.Add().Target = material.FrontNearTextureOffset;
		offset.Drives.Add().Target = material.FrontFarTextureOffset;
		offset.Drives.Add().Target = material.BehindNearTextureOffset;
		offset.Drives.Add().Target = material.BehindFarTextureOffset;
		var panner = root.AttachComponent<Panner2D>();
		panner.Speed = float2.One;
		panner.Target = offset.Value;
		return model.mesh;
	}

	private static void Place(Box box) {
		var reference = box.Nodes[0].Slot;
		// The root lives outside the graph. Use its actual orthogonal axes even if a
		// rotated node under a non-uniformly scaled parent has a sheared transform.
		var scale = MathX.Abs(reference.GlobalScale.x);
		if (scale == 0 || !float.IsFinite(scale)) {
			box.Root.ActiveSelf = false;
			return;
		}
		var rotation = reference.GlobalRotation.Normalized;
		var frame = float4x4.Transform(reference.GlobalPosition, rotation, float3.One * scale);
		var inverse = frame.AffineInverseFast;
		var bounds = BoundingBox.Empty();
		foreach (var visual in box.Nodes) {
			if (visual.Slot.GetComponent<BoxCollider>() is not { } collider) continue;
			var transform = inverse.MultiplyAffineFast(visual.Slot.LocalToGlobal);
			var center = transform.TransformPoint3x4(collider.LocalBoundsOffset);
			// Projecting the three half axes gives the extrema of all eight corners.
			var extent = MathX.Abs(transform).TransformVector(collider.Size.Value * 0.5f);
			bounds.Encapsulate(center - extent);
			bounds.Encapsulate(center + extent);
		}
		box.Root.ActiveSelf = bounds.IsValid;
		if (!bounds.IsValid) return;
		box.Root.GlobalPosition = frame.TransformPoint3x4(bounds.Center);
		box.Root.GlobalRotation = rotation;
		box.Root.GlobalScale = float3.One * scale;
		var size = bounds.Size + float3.One * (2f * Margin);
		// Ignore rounding noise during rigid drags so the engine can keep the same mesh.
		if (!box.Mesh.Size.Value.Approximately(size, 0.1f)) box.Mesh.Size.Value = size;
	}
}
