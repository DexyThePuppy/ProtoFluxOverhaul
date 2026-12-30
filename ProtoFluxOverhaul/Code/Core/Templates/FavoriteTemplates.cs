using ResoniteModLoader;

namespace ProtoFluxOverhaul;

internal enum TemplateKind { Node, Wire, Connector, Sounds, Particles }

// Each world loads local copies. A preset overrides individual favorites with linked or embedded items.
internal static class FavoriteTemplates {
	private sealed class Item(string tag, string label, PfoFeatures feature) {
		internal readonly string Tag = tag, Label = label;
		internal readonly PfoFeatures Feature = feature;
		internal Func<Uri> Pick;
		internal Action<World> Changed;
	}

	// Kind names are part of saved slot names. The labels here are the singular inventory names.
	private static readonly Item[] Items = [
		new("pfonode", "Node", PfoFeatures.Nodes),
		new("pfowire", "Wire", PfoFeatures.Wires | PfoFeatures.ImpulseVisualizer),
		new("pfoconnector", "Connector", PfoFeatures.Wires),
		new("pfosounds", "Sound", PfoFeatures.Sounds),
		new("pfoparticles", "Particle", PfoFeatures.Particles)
	];
	private static readonly Item Preset = new("pfopreset", "Preset", PfoFeatures.All);
	private static readonly TemplateKind[] Kinds = Enum.GetValues<TemplateKind>();
	private static readonly Dictionary<string, TemplateKind> KindsByTag = Kinds.ToDictionary(Tag, StringComparer.Ordinal);
	private static readonly ConditionalWeakTable<World, State> States = new();
	private const double RetryDelay = 60;
	// Marks an entry whose load was thrown away. No pick equals it, so the next Check acts on whatever is picked by then.
	private static readonly Uri Discarded = new("pfo:discarded");
	private static bool warned;

	private sealed class Entry {
		internal Uri Uri;
		internal bool Requested, Omitted;
		internal LoadedTemplate Loaded;
		internal int Generation;
		// Null for a healthy pick, infinity for an invalid item, otherwise the next download attempt.
		internal double? RetryAt;
		// The engine never finishes a load whose holder was removed.
		internal LoadedTemplate Pending;
		// Set when a Check that threw was logged, so it isn't logged every second. Cleared when a Check passes.
		internal bool Reported;
	}

	private sealed class State {
		internal readonly Entry[] Entries = Array.ConvertAll(Kinds, static _ => new Entry());
		// All five kinds share one read of the current preset.
		internal Uri Preset;
		internal Task<Dictionary<TemplateKind, Uri>> Links;
		internal Action Tick;
	}

	// Run on the world thread when this template finishes loading, fails or is cleared.
	internal static void OnChange(TemplateKind kind, Action<World> handler) => Items[(int)kind].Changed += handler;

	private static void Notify(World world, TemplateKind kind) {
		try { Items[(int)kind].Changed?.Invoke(world); }
		catch (Exception e) { Logger.Error("Failed to apply the " + Name(kind) + " template", e); }
	}

	private static bool AnyAvailable => ModuleHost.Features != PfoFeatures.None;
	internal static string Tag(TemplateKind kind) => Items[(int)kind].Tag;
	private static string Name(TemplateKind kind) => Items[(int)kind].Label.ToLowerInvariant();

	private static TemplateKind? Tagged(Slot slot) =>
		slot.Tag is { } tag && KindsByTag.TryGetValue(tag, out var kind) ? kind : null;

	private static bool IsPresetRoot(Slot slot) => slot.Tag == Preset.Tag;

	// Leave spawned templates and presets intact while the user edits them.
	internal static bool InTemplate(Slot slot) =>
		slot.FindNearestParent<Slot>(static ancestor => Tagged(ancestor).HasValue || IsPresetRoot(ancestor)) != null;

	// Items saved from a hand can have one untagged wrapper. A preset is already a root.
	private static Slot ItemRoot(Slot saved) =>
		saved.ChildrenCount > 0 && !IsPresetRoot(saved) && Tagged(saved) == null ? saved[0] : saved;

	// SpecialItemsLib is optional, so it is found by reflection instead of referenced. Without it nothing can be favorited.
	internal static void Register() {
		var register = AppDomain.CurrentDomain.GetAssemblies()
			.FirstOrDefault(a => a.GetName().Name == "SpecialItemsLib")?.GetType("SpecialItemsLib.SpecialItemsLib")
			?.GetMethod("RegisterItem", [typeof(string), typeof(string)]);
		if (register == null) {
			if (!warned) ResoniteMod.Msg("SpecialItemsLib is not installed, so nothing can be favorited as a template.");
			warned = true;
			return;
		}
		foreach (var item in Items)
			Register(register, item, $"ProtoFlux {item.Label} Template");
		Register(register, Preset, "ProtoFlux Template Preset");
	}

	private static void Register(System.Reflection.MethodInfo register, Item item, string name) {
		if (item.Pick != null || !ModuleHost.Has(item.Feature)) return;
		try {
			item.Pick = Reader(register.Invoke(null, [item.Tag, name]));
		} catch (Exception e) {
			Logger.Error("Failed to register the " + item.Label.ToLowerInvariant() + " template item", e);
		}
	}

	// Bind once per registration. SpecialItemsLib 2.0.3 uses a field, newer builds expose a property.
	private static Func<Uri> Reader(object item) {
		var type = item.GetType();
		if (type.GetProperty("ItemUri")?.GetMethod is { } get) return get.CreateDelegate<Func<Uri>>(item);
		var read = AccessTools.FieldRefAccess<Uri>(type, "Uri");
		return () => read(item);
	}

	// A preset can leave out a kind. Pending and invalid picks still count until we know otherwise.
	internal static bool HasPick(World world, TemplateKind kind) =>
		States.TryGetValue(world, out var state) && state.Entries[(int)kind] is { Uri: not null, Omitted: false };

	// Null while nothing is favorited, the item is still loading or it failed to load.
	internal static LoadedTemplate Get(World world, TemplateKind kind) {
		if (Items[(int)kind].Pick == null || world.IsDisposed || world.IsDestroyed) return null;
		var state = States.GetOrCreateValue(world);
		var entry = state.Entries[(int)kind];
		if (!entry.Requested) Request(world, state, kind);
		return entry.Loaded;
	}

	// Equipping the tool requests all registered kinds in a single pass.
	private static void Request(World world, State state, params ReadOnlySpan<TemplateKind> kinds) {
		bool added = false;
		foreach (var kind in kinds) {
			var entry = state.Entries[(int)kind];
			if (entry.Requested || Items[(int)kind].Pick == null) continue;
			entry.Requested = true;
			added = true;
		}
		if (!added) return;
		if (state.Tick == null) {
			state.Tick = () => {
				if (world.IsDisposed || world.IsDestroyed) return;
				world.RunInSeconds(1f, state.Tick);
				Check(world, state);
			};
			world.RunInSeconds(1f, state.Tick);
		}
		Check(world, state);
	}

	private static void Check(World world, State state) {
		var preset = Preset.Pick?.Invoke();
		if (!Equals(preset, state.Preset) || state.Links is { IsCompletedSuccessfully: true, Result: null }) {
			state.Preset = preset;
			state.Links = null;
		}
		foreach (var kind in Kinds) {
			var entry = state.Entries[(int)kind];
			if (!entry.Requested) continue;
			try {
				Check(world, kind, entry, state);
				entry.Reported = false;
			} catch (Exception e) {
				if (entry.Reported) continue;
				entry.Reported = true;
				Logger.Error("Failed to check the favorited " + Name(kind) + " template", e);
			}
		}
	}

	private static void Check(World world, TemplateKind kind, Entry entry, State state) {
		var selected = state.Preset ?? Items[(int)kind].Pick();
		if (entry.Pending is { } pending) {
			// A slow fetch must not block clearing or switching the favorite.
			if (pending.Holder is not { IsRemoved: true } && Equals(selected, entry.Uri)) return;
			pending.Dispose();
			entry.Pending = null;
			entry.Uri = Discarded;
		}
		bool same = Equals(selected, entry.Uri);
		if (same && (entry.RetryAt == null || world.Time.WorldTime < entry.RetryAt)) return;
		if (!same) entry.RetryAt = null;
		entry.Omitted = false;
		entry.Uri = selected;
		entry.Generation++;
		// Keep the current look until its replacement loads. Clearing the pick takes effect immediately.
		if (selected != null && SharedAssets.CanShare(world, selected, allowRecord: true)) {
			if (!same && state.Preset == null) Forget(selected, failedOnly: false);
			// StartTask keeps each continuation on this world's update queue.
			var template = entry.Pending = new LoadedTemplate(world, kind, entry.Generation);
			_ = world.Coroutines.StartTask(static a => Load(a.world, a.kind, a.entry, a.selected, a.state, a.template),
				(world, kind, entry, selected, state, template));
			return;
		}
		if (selected != null) Logger.Warn($"Ignoring an unsupported {Name(kind)} template address.");
		Drop(entry);
		Notify(world, kind);
	}

	private static void Drop(Entry entry) {
		entry.Loaded?.Dispose();
		entry.Loaded = null;
	}

	// Exclude graphs and dynamic variables so a template cannot bind to live world variables.
	private static bool KeepType(Type type) => type?.Namespace?.StartsWith("FrooxEngine.ProtoFlux", StringComparison.Ordinal) != true
		&& !typeof(IDynamicVariable).IsAssignableFrom(type);

	// Only the clips of a sound pack are read, so its panel, which is most of the item, is never loaded.
	private static bool KeepSound(Type type) =>
		type != null && (typeof(IAssetProvider<AudioClip>).IsAssignableFrom(type) || typeof(AudioClipPlayer).IsAssignableFrom(type));

	private static async Task Load(World world, TemplateKind kind, Entry entry, Uri pick, State state, LoadedTemplate template) {
		var uri = pick;
		bool linked = false, downloaded = false;
		try {
			if (entry.Pending != template) return;
			if (state.Preset != null) {
				var links = await (state.Links ??= ReadPreset(world, pick));
				if (Stale()) return;
				if (links == null) { Retry(); return; }
				if (!links.TryGetValue(kind, out var link)) {
					entry.Omitted = true;
					Reject();
					return;
				}
				if (link != null) {
					if (!SharedAssets.CanShare(world, link, allowRecord: true)) {
						Reject($"Ignoring an unsupported {Name(kind)} link in the preset.");
						return;
					}
					linked = true;
					uri = link;
					Forget(uri, failedOnly: false);
				}
			}

			// A preset can omit most kinds. Only materialize slots for the ones it supplies.
			var holder = template.Holder = world.AddLocalSlot("PFO Template " + kind);
			template.Assets = world.AddLocalSlot("PFO Template Assets " + kind);
			var references = new ReferenceTranslator();
			try {
				downloaded = await holder.LoadObjectAsync(uri, template.Assets, references, false, false, kind == TemplateKind.Sounds ? KeepSound : KeepType);
			} finally {
				RemoveDependencies(world, holder, references);
			}
			if (Stale()) return;
			if (!downloaded) { Retry(); return; }

			var root = ItemRoot(holder);
			if (!linked && IsPresetRoot(root)) {
				template.Part = root.FindChild(part => part.Tag == Tag(kind));
				if (template.Part == null) {
					entry.Omitted = true;
					Reject();
					return;
				}
			} else if (Tagged(root) != kind) {
				Reject($"The favorited item is not a {Name(kind)} template. Its root slot's Tag has to be {Tag(kind)}.");
				return;
			}
			holder.ActiveSelf = false;
			if (!template.Resolve()) { Reject(); return; }
		} catch (Exception e) {
			if (entry.Pending != template || world.IsDisposed || world.IsDestroyed) return;
			Logger.Error("Failed to load the favorited " + Name(kind) + " template", e);
			if (downloaded) Reject();
			else Retry();
			return;
		}
		entry.Pending = null;
		Drop(entry);
		entry.RetryAt = null;
		entry.Loaded = template;
		Notify(world, kind);

		bool Stale() {
			if (entry.Pending != template || world.IsDisposed || world.IsDestroyed) return true;
			if (template.Holder is not { IsRemoved: true } && Equals(Preset.Pick?.Invoke() ?? Items[(int)kind].Pick(), pick)) return false;
			entry.Pending = null;
			entry.Uri = Discarded;
			template.Dispose();
			return true;
		}

		void Retry() {
			Forget(uri, failedOnly: true);
			Reject($"Could not load the {Name(kind)} template. Retrying in one minute.", world.Time.WorldTime + RetryDelay);
		}

		void Reject(string warning = null, double retryAt = double.PositiveInfinity) {
			entry.Pending = null;
			template.Dispose();
			Drop(entry);
			bool first = entry.RetryAt == null;
			entry.RetryAt = retryAt;
			if (!first) return;
			if (warning != null) Logger.Warn(warning);
			Notify(world, kind);
		}
	}

	// A null result means the preset failed. A null entry means that kind is embedded.
	private static async Task<Dictionary<TemplateKind, Uri>> ReadPreset(World world, Uri uri) {
		Forget(uri, failedOnly: false);
		Slot holder = null, assets = null;
		var references = new ReferenceTranslator();
		try {
			holder = world.AddLocalSlot("PFO Template Preset");
			assets = world.AddLocalSlot("PFO Template Assets Preset");
			if (!await holder.LoadObjectAsync(uri, assets, references, false, false, static type => type == typeof(ValueField<Uri>))
				|| holder.IsRemoved) return null;
			var root = ItemRoot(holder);
			if (!IsPresetRoot(root)) return null;
			var links = new Dictionary<TemplateKind, Uri>();
			foreach (var part in root.Children) {
				if (Tagged(part) is { } kind) links.TryAdd(kind, part.GetComponent<ValueField<Uri>>()?.Value.Value);
			}
			return links;
		} catch (Exception e) {
			Logger.Error("Failed to load the favorited preset", e);
			return null;
		} finally {
			RemoveDependencies(world, holder, references);
			if (holder is { IsRemoved: false }) holder.Destroy();
			if (assets is { IsRemoved: false }) assets.Destroy();
		}
	}

	// CollectAll creates a root container. Check every child to distinguish concurrent loads with the same name.
	private static void RemoveDependencies(World world, Slot holder, ReferenceTranslator references) {
		if (holder is not { IsRemoved: false } || world.IsDisposed || world.IsDestroyed || references.Local2Global.Count == 0) return;
		string name = holder.Name + " - Dependencies";
		foreach (var slot in world.RootSlot.Children) {
			if (slot.Name != name || slot.ChildrenCount == 0 || slot.ComponentCount != 0 ||
				slot.GetAllocatingUser()?.IsLocalUser != true || !slot.Children.All(child => references.HasReference(child.ReferenceID))) continue;
			slot.Destroy();
			return;
		}
	}

	// Record lookups, including failures, stay cached for the session. Refresh on repick or retry.
	private static void Forget(Uri uri, bool failedOnly) {
		try {
			ForgetCached(uri, failedOnly);
		} catch (Exception e) {
			Logger.Error("Failed to forget a cached record lookup", e);
		}
	}

	// Not inlined, so if an engine update changes cachedRecords, the exception is thrown at the call inside Forget's try.
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void ForgetCached(Uri uri, bool failedOnly) {
		var cache = Engine.Current.Cloud.Records.cachedRecords;
		lock (cache) {
			foreach (var results in cache.Values) {
				if (results.TryGetValue(uri, out var result) && (!failedOnly || result.IsError)) results.Remove(uri);
			}
		}
	}

	[HarmonyPatch(typeof(ProtoFluxTool), nameof(ProtoFluxTool.OnEquipped))]
	private static class EquipPatch {
		private static bool Prepare() => AnyAvailable;

		private static void Postfix(ProtoFluxTool __instance) {
			try {
				if (!Config.GetValue(ENABLED) || !Permissions.IsLocalTool(__instance)) return;
				var world = __instance.World;
				if (world.IsDisposed || world.IsDestroyed) return;
				Request(world, States.GetOrCreateValue(world), Kinds);
				Notify(world, TemplateKind.Sounds);
				Notify(world, TemplateKind.Particles);
			} catch (Exception e) {
				Logger.Error("Failed to load the favorited templates", e);
			}
		}
	}

	// Keep only the root tag. The engine also indexes child names inside presets.
	[HarmonyPatch(typeof(SlotHelper), nameof(SlotHelper.GenerateTags), typeof(Slot), typeof(HashSet<string>))]
	private static class SaveTagPatch {
		[ThreadStatic] private static int depth;

		private static bool Prepare() => AnyAvailable;

		private static void Prefix() => depth++;

		// The postfix doesn't run when the save throws.
		private static void Finalizer(Exception __exception) {
			if (__exception != null) depth--;
		}

		private static void Postfix(Slot slot, HashSet<string> tags) {
			if (--depth > 0) return;
			var root = ItemRoot(slot);
			var labeled = Tagged(root);
			if (IsPresetRoot(root)) tags.Add(Preset.Tag);
			else tags.Remove(Preset.Tag);
			foreach (var kind in Kinds) {
				// Save tags even for modules the user might install later.
				if (kind == labeled) tags.Add(Tag(kind));
				else tags.Remove(Tag(kind));
			}
		}
	}
}
