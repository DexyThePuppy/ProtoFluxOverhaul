using FrooxEngine.PhotonDust;

using Renderite.Shared;

namespace ProtoFluxOverhaul;

// A favorited item loaded into local slots of one world. Anything other clients must see is cloned into
// the networked shared assets, since a synced field cannot reference a local provider.
internal sealed class LoadedTemplate(World world, TemplateKind kind, int generation) {
	internal Slot Holder, Assets;
	private static readonly HashSet<string> SoundRoles = new(StringComparer.OrdinalIgnoreCase) {
		"Connect", "Delete", "Grab", "WireDrag", "NodeCreate", "NodeGrab", "NodeRelease", "NodeDelete",
		"NodeSelect", "SelectionClear", "ButtonHover", "ButtonPress", "CheckboxOn", "CheckboxOff"
	};
	private static readonly HashSet<string> ParticleRoles = new(StringComparer.OrdinalIgnoreCase) {
		"Grab", "Connect", "Delete", "Pulse", "NodeCreate", "NodeDelete"
	};

	// The slot Resolve reads from. It is the holder, or the part of a favorited preset that belongs to this kind.
	internal Slot Part { get; set; }
	private Slot Root => Part ?? Holder;
	private readonly Dictionary<(IAssetProvider, string), IAssetProvider> clones = new();
	private readonly Dictionary<string, List<IAssetProvider<AudioClip>>> sounds = kind == TemplateKind.Sounds ? new(StringComparer.OrdinalIgnoreCase) : null;
	private readonly Dictionary<string, Slot> effectSlots = kind == TemplateKind.Particles ? new(StringComparer.OrdinalIgnoreCase) : null;
	private readonly Dictionary<string, LoadedEffect> effects = kind == TemplateKind.Particles ? new(StringComparer.OrdinalIgnoreCase) : null;
	private Slot shared;
	private bool checkingWires;

	internal Slot NodeVisual { get; private set; }
	internal IAssetProvider<Material> InputWire { get; private set; }
	internal IAssetProvider<Material> OutputWire { get; private set; }
	// The template wire's mesh. Wires take its settings, and its type when it is a TubeWireMesh and not the engine's strip.
	internal WireMeshBase WireMesh { get; private set; }
	internal StaticTexture2D WireStrip { get; private set; }
	// The wire material has its own scrolling, so the scroll settings don't apply to it.
	internal bool Animated { get; private set; }
	// The favorited connector strip. It has six rows, from the top: scalar, 2D, 3D and 4D vectors, flow input, flow output.
	internal StaticTexture2D ConnectorAtlas { get; private set; }
	// If the item has a tube, every connector becomes a tube with that renderer's material, used as authored.
	internal TubeWireMesh ConnectorTube { get; private set; }
	internal IAssetProvider<Material> ConnectorTubeMaterial { get; private set; }
	// Set when an item with a tube also shows its flat strip. Connectors then keep their flat picture inside the tube.
	internal bool ShowsConnectorPicture { get; private set; }
	// Set when the item has a slot named "Impulse Mask". A traveling impulse then shows only where the wire does.
	// A texture on that slot, laid out like the wire's strip, is the mask. Without one the wire's own texture is.
	internal bool MasksImpulse { get; private set; }
	internal IAssetProvider<ITexture2D> ImpulseMask { get; private set; }

	internal Dictionary<string, List<IAssetProvider<AudioClip>>>.KeyCollection SoundNames => sounds.Keys;
	internal Dictionary<string, Slot>.KeyCollection EffectNames => effectSlots.Keys;
	internal List<IAssetProvider<AudioClip>> Sounds(string role) => sounds.GetValueOrDefault(role);

	// Copy only effects the pack actually supplies into the shared assets.
	internal LoadedEffect Effect(string role) {
		if (effects.TryGetValue(role, out var effect) && !effect.Root.IsRemoved) return effect;
		if (!effectSlots.TryGetValue(role, out var source) || source.IsRemoved) return null;
		// Only assets and PhotonDust components are copied. A preview mesh or a light would show at the world's origin.
		var settings = new DuplicationSettings {
			SlotFilter = static slot => slot.Name is not ("Thumbnail" or "Preview"),
			ComponentFilter = static component => component is IAssetProvider || component.GetType().Namespace == typeof(ParticleEmitter).Namespace
		};
		var root = source.Duplicate(SharedSlot(), keepGlobalTransform: false, settings);
		root.Name = role + " Particles";
		root.SetIdentityTransform();
		root.ActiveSelf = true;
		// References to materials and textures elsewhere in the item are pointed at shared clones, as for any template.
		foreach (var component in root.GetComponentsInChildren<Component>())
			component.ForeachSyncMember<ISyncRef>(ShareAssetReference);
		effect = new LoadedEffect { Root = root };
		foreach (var emitter in root.GetComponentsInChildren<ParticleEmitter>()) {
			// Enable the shared emitter at zero rate. Cloning a disabled emitter and enabling it later would
			// trigger both its start and activation bursts.
			float rate = emitter.Rate.Value, burstMin = emitter.BurstOnActivatedMin.Value, burstMax = emitter.BurstOnActivatedMax.Value;
			emitter.Rate.Value = emitter.BurstOnActivatedMin.Value = emitter.BurstOnActivatedMax.Value = 0f;
			emitter.Enabled = true;
			var at = emitter.Slot;
			if (emitter.System.Target == null || !at.IsActive) continue;
			effect.Emitters.Add(new(emitter, root.GlobalPointToLocal(at.GlobalPosition), root.GlobalRotationToLocal(at.GlobalRotation),
				root.GlobalScaleToLocal(at.GlobalScale), rate, burstMin, burstMax));
		}
		return effects[role] = effect;
	}

	// What the local user styled switches away from a dropped template, but a node someone duplicated or saved with that
	// look still draws with the shared clones. Release destroys them once nothing uses them.
	internal void Dispose() {
		if (Holder is { IsRemoved: false }) Holder.Destroy();
		if (Assets is { IsRemoved: false }) Assets.Destroy();
		if (shared is { IsRemoved: false }) Release(shared, 5f);
	}

	private static void Release(Slot slot, float delay) => slot.RunInSeconds(delay, () => {
		if (InUse(slot)) Release(slot, 60f);
		else slot.Destroy();
	});

	// Follow asset dependencies out to an actual user. Ignore local loaders, internal references and cycles
	// within the clone.
	private static bool InUse(Slot slot) {
		var seen = new HashSet<IAssetProvider>();
		return slot.GetComponentInChildren<IAssetProvider>(provider => HasExternalUser(provider, slot, seen)) != null;
	}

	private static bool HasExternalUser(IAssetProvider provider, Slot slot, HashSet<IAssetProvider> seen) {
		if (!seen.Add(provider)) return false;
		foreach (var reference in provider.References) {
			if (reference.IsLocalElement || reference.FindNearestParent<Slot>() is not { } user || user.IsLocalElement || user.IsChildOf(slot, includeSelf: true)) continue;
			if (reference.FindNearestParent<IAssetProvider>() is not { } owner || HasExternalUser(owner, slot, seen)) return true;
		}
		return false;
	}

	internal bool Resolve() {
		if (kind == TemplateKind.Node) {
			NodeVisual = Root.FindChildInHierarchy(ProtoFluxNodeVisual.SLOT_NAME);
			if (NodeVisual == null)
				Logger.Warn("The favorited node has no visual. Save it unpacked, with the node still showing its UI.");
			return NodeVisual != null;
		}
		if (kind == TemplateKind.Sounds) {
			// A role can have several clips, including one linked from a panel button.
			Root.ForeachChild(slot => {
				string name = Role(slot.Name, "Sound");
				if (!SoundRoles.Contains(name)) return;
				slot.ForeachChild(part => {
					IAssetProvider<AudioClip> clip = part.GetComponent<StaticAudioClip>();
					clip ??= part.GetComponent<AudioClipPlayer>()?.Clip.Target;
					if (clip == null) return;
					if (!sounds.TryGetValue(name, out var clips)) sounds[name] = clips = new();
					clips.AddUnique(clip);
				}, includeSelf: true);
			});
			if (sounds.Count == 0) Logger.Warn("The favorited sound item has no audio clips.");
			return sounds.Count > 0;
		}
		if (kind == TemplateKind.Particles) {
			Root.ForeachChild(slot => {
				string name = Role(slot.Name, "Particles");
				if (!ParticleRoles.Contains(name) || effectSlots.ContainsKey(name) || IsPreviewSlot(slot)) return;
				// The copy must include both the emitter and its particle system.
				if (slot.GetComponentInChildren<ParticleEmitter>(emitter => emitter.System.Target?.Slot.IsChildOf(slot, includeSelf: true) == true) != null)
					effectSlots[name] = slot;
			});
			if (effectSlots.Count == 0)
				Logger.Warn("The favorited particle item has no effect. Name a slot Grab, Connect, Delete, Pulse, Node Create or Node Delete Particles and put an emitter and its particle system in it.");
			return effectSlots.Count > 0;
		}
		if (kind == TemplateKind.Connector) {
			// An item with several textures, like a wire with its own connectors, names the strip's slot "Connector Atlas".
			var strip = Root.FindChildInHierarchy("Connector Atlas")?.GetComponent<StaticTexture2D>()
				?? Root.GetComponentInChildren<StaticTexture2D>(static texture => !IsPreviewSlot(texture.Slot));
			ConnectorAtlas = Clone(strip) as StaticTexture2D;
			if (ConnectorAtlas == null) {
				Logger.Warn("The favorited connector item has no texture.");
				return false;
			}
			// Sprites cut their rows from the clone. Clamping keeps a row from picking up pixels of the opposite edge.
			if (ConnectorAtlas != strip) ConnectorAtlas.WrapMode = TextureWrapMode.Clamp;
			// Only a TubeWireMesh renderer counts, so the item's preview quad isn't taken for the tube. The mesh's texture
			// coordinates pick the row, so the tube's material holds the strip at scale 1 and is cloned as it is.
			var stub = Root.FindChildInHierarchy("Connector Tube")?.GetComponent<MeshRenderer>()
				?? Root.GetComponentInChildren<MeshRenderer>(static renderer => renderer.Mesh.Target is TubeWireMesh && renderer.Materials.Count > 0 && !IsPreviewSlot(renderer.Slot));
			if (stub?.Mesh.Target is TubeWireMesh shape && stub.Materials.GetOrNull(0) is { } material) {
				ConnectorTube = shape;
				ConnectorTubeMaterial = (IAssetProvider<Material>)Clone(material, "Tube");
				CloneAnimation((Component)material, (Component)ConnectorTubeMaterial, mirror: false);
				// The quad a pasted image comes with is the item's picture of its strip. While it is shown, connectors
				// keep their flat picture.
				ShowsConnectorPicture = Root.GetComponentInChildren<MeshRenderer>(picture => picture != stub && picture.Enabled
					&& picture.Mesh.Target is not (null or WireMeshBase) && !IsPreviewSlot(picture.Slot) && IsVisibleInTemplate(picture.Slot)) != null;
			}
			return true;
		}
		var renderer = Root.GetComponentInChildren<MeshRenderer>(static renderer => renderer.Mesh.Target is WireMeshBase && !IsPreviewSlot(renderer.Slot))
			?? Root.GetComponentInChildren<MeshRenderer>(static renderer => renderer.Materials.Count > 0 && !IsPreviewSlot(renderer.Slot));
		var source = renderer?.Materials.GetOrNull(0);
		if (source == null) {
			Logger.Warn("The favorited wire has no renderer with a material.");
			return false;
		}
		WireStrip = WireAtlas.Strip(source)?.Texture as StaticTexture2D;
		// A standalone visualizer only needs the strip, never the material drivers or tube.
		if (!ModuleHost.Has(PfoFeatures.Wires) && ModuleHost.Has(PfoFeatures.ImpulseVisualizer)) return WireStrip != null;
		// Input and output wires scroll in opposite directions, so each gets a material of its own.
		InputWire = (IAssetProvider<Material>)Clone(source, "Input");
		OutputWire = (IAssetProvider<Material>)Clone(source, "Output");
		WireMesh = renderer.Mesh.Target as WireMeshBase;
		var mask = Root.FindChildInHierarchy("Impulse Mask");
		MasksImpulse = mask != null;
		ImpulseMask = Clone(mask?.GetComponent<StaticTexture2D>()) as IAssetProvider<ITexture2D>;
		// Keep authored scrolling. Tubes reverse U, so mirror the output for tubes and the input for strips.
		bool tube = WireMesh is TubeWireMesh;
		Animated = CloneAnimation((Component)source, (Component)InputWire, mirror: !tube) | CloneAnimation((Component)source, (Component)OutputWire, mirror: tube);
		return true;
	}

	// A slot's name without its spaces and the trailing suffix. "Node Create Sound" gives NodeCreate.
	private static string Role(string name, string suffix) {
		name = name?.Replace(" ", "") ?? "";
		return name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? name[..^suffix.Length] : name;
	}

	// Exclude inventory thumbnails and the visible wire and connector samples.
	private static bool IsPreviewSlot(Slot slot) =>
		slot.FindNearestParent<Slot>(static ancestor => ancestor.Name is "Thumbnail" or "Preview") != null;

	// Whether a slot is active within the item. The holder itself is hidden, so the engine's IsActive is always false.
	private bool IsVisibleInTemplate(Slot slot) {
		for (; slot != null && slot != Holder; slot = slot.Parent) {
			if (!slot.ActiveSelf) return false;
		}
		return true;
	}

	// Recreates the Panner2Ds and float2 ValueCopys that drive the original's fields, such as a texture offset, on the
	// clone's own fields. Returns whether there were any.
	private static bool CloneAnimation(Component original, Component copy, bool mirror) {
		bool any = false;
		foreach (var component in original.Slot.Components) {
			if (component is not Panner2D panner || CorrespondingMember(original, copy, panner.Target) is not IField<float2> target) continue;
			var clone = copy.Slot.CopyComponent(panner);
			clone.Target = target;
			if (mirror) clone.Speed = new float2(-clone.Speed.x, clone.Speed.y);
			any = true;
		}
		foreach (var component in original.Slot.Components) {
			if (component is not ValueCopy<float2> link || CorrespondingMember(original, copy, link.Source.Target) is not IField<float2> source
				|| CorrespondingMember(original, copy, link.Target.Target) is not IField<float2> target) continue;
			target.DriveFrom(source);
			any = true;
		}
		return any;
	}

	private static ISyncMember CorrespondingMember(Worker original, Worker copy, ISyncMember member) {
		int index = original.IndexOfMember(member);
		return index < 0 ? null : copy.GetSyncMember(index);
	}

	// A component loaded into a local slot still gets an ordinary id, so its slot is checked too.
	internal static bool IsLocal(IWorldElement element) => element.IsLocalElement || element is Component { Slot.IsLocalElement: true };

	// Directional materials get their own drivers even when the template
	// references a material outside the item. Other shared assets can be reused.
	internal IAssetProvider Clone(IAssetProvider source, string variant = null) {
		if (source == null || source.IsRemoved || (variant == null && !IsLocal(source))) return source;
		if (clones.TryGetValue((source, variant), out var existing) && !existing.IsRemoved) return existing;
		var original = (Component)source;
		var copy = SharedSlot().AddSlot(variant ?? original.Slot.Name, false).CopyComponent(original);
		clones[(source, variant)] = (IAssetProvider)copy;
		// The copy still references the item's own textures, and lists such as a font's fallbacks reference its fonts.
		copy.ForeachSyncMember<ISyncRef>(ShareAssetReference);
		return (IAssetProvider)copy;
	}

	internal Slot SharedSlot() {
		if (shared == null || shared.IsRemoved)
			shared = SharedAssets.GetUserAssetsSlot(world, "Templates").AddSlot(kind + " " + generation, false);
		return shared;
	}

	// A world save collects referenced materials from __TEMP but drops the components driving them.
	// Keep just the animated directions in use, still shared by every wire using this template.
	internal void KeepAnimation(IAssetProvider<Material> material) {
		if (material is not Component { Slot: { PersistentSelf: false } slot } || slot.Parent != shared ||
			slot.GetComponent<Panner2D>() == null) return;
		if (shared.Parent != world.AssetsSlot) {
			shared.SetParent(world.AssetsSlot, false);
			shared.Name = "ProtoFluxOverhaul Wires";
		}
		shared.PersistentSelf = true;
		slot.PersistentSelf = true;
	}

	// Wait for the retiring renderer to release its reference. A cut can also reconnect in the same update.
	internal void CheckAnimations() {
		if (checkingWires || shared is not { IsRemoved: false, PersistentSelf: true }) return;
		checkingWires = true;
		shared.RunInUpdates(2, () => {
			checkingWires = false;
			shared.PersistentSelf = Used(InputWire) | Used(OutputWire);
		});

		bool Used(IAssetProvider<Material> material) {
			if (material is not Component { IsRemoved: false, Slot: { PersistentSelf: true } slot } || slot.Parent != shared) return false;
			return slot.PersistentSelf = material.References.Any(static r => !r.IsRemoved && r.IsPersistent);
		}
	}

	private void ShareAssetReference(ISyncRef reference) {
		if (reference.Target is not { } target || !IsLocal(target)) return;
		reference.TrySet(target is IAssetProvider provider ? Clone(provider) : null);
	}
}

// One effect of a particle template, with its systems and emitters copied into the shared assets so the session sees it.
// The shared emitters emit nothing. Each play copies them with the item's rate and burst, placed as in the effect.
internal sealed class LoadedEffect {
	internal sealed record Emitter(ParticleEmitter Shared, float3 Position, floatQ Rotation, float3 Scale, float Rate, float BurstMin, float BurstMax);

	internal Slot Root;
	internal readonly List<Emitter> Emitters = new();
}
