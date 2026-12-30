using System.Reflection;

using ResoniteModLoader;

namespace ProtoFluxOverhaul;

public class ProtoFluxOverhaul : ResoniteMod {
	public static PfoConfiguration Config;
	private static readonly List<IPfoModule> RunningModules = new();
	// Set when the loader raises a change event, so PfoConfiguration.UnsetPatch knows whether it has to forward one.
	[ThreadStatic] internal static bool ChangeRaised;

	public override string Name => "ProtoFluxOverhaul";
	public override string Author => "Dexy, NepuShiro";
	public override string Version => "1.6.0";
	public override string Link => "https://github.com/DexyThePuppy/ProtoFluxOverhaul";

	public ProtoFluxOverhaul() => LoaderCoalescing.Install();

	public override void DefineConfiguration(ModConfigurationDefinitionBuilder builder) {
		ModuleHost.Discover();
		foreach (var setting in Setting.All)
			builder.Key(setting.NativeKey);
	}

	public override void OnEngineInit() {
		// A headless has no renderer and nothing to style, so nothing is patched and no module starts.
		if (Headless()) {
			Msg("No renderer, so this is a headless. ProtoFluxOverhaul patches nothing and stays off.");
			return;
		}
		var native = GetConfiguration();
		Config = new PfoConfiguration(native);
		native.OnThisConfigurationChanged += OnConfigurationChanged;

		ModulePatches.PatchEach();
		foreach (var module in ModuleHost.Modules) {
			try {
				module.Initialize();
				RunningModules.Add(module);
			} catch (Exception e) {
				ModulePatches.Unpatch(module.GetType().Assembly);
				Logger.Error(module.Feature + " failed to start and is disabled", e);
			}
		}
		FavoriteTemplates.Register();
		LocalIdRepair.Start();
		if (Engine.Current != null) {
			Engine.Current.OnReady += FavoriteTemplates.Register;
			Engine.Current.OnReady += LocalIdRepair.Start;
		}
		Msg("Loaded modules: " + string.Join(", ", RunningModules.Select(module => module.Feature)));
	}

	// Isolate the renderer check so a renamed property cannot prevent startup.
	private static bool Headless() {
		try {
			return HasNoRenderer();
		} catch (Exception e) {
			Logger.Error("Could not tell whether this is a headless, running as a client", e);
			return false;
		}
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static bool HasNoRenderer() => Engine.Current?.RenderSystem is { HasRenderer: false };

	private static void OnConfigurationChanged(ConfigurationChangedEvent change) {
		ChangeRaised = true;
		// MonkeyLoader stores a computed default on its first read and reports that as a change.
		if (change.Label != "Default") SettingChanged(change.Key);
	}

	internal static void SettingChanged(ModConfigurationKey nativeKey) {
		var setting = Array.Find(Setting.All, candidate => candidate.NativeKey == nativeKey);
		if (setting == null) return;
		foreach (var module in RunningModules) {
			try {
				module.ConfigurationChanged(setting);
			} catch (Exception e) {
				Logger.Error(module.Feature + " failed to apply " + setting.Name, e);
			}
		}
	}

	// The settings UI lists these in declaration order: grouped by module, in the order the modules load. A section's
	// header is hidden together with its module.
	public static readonly Setting<dummy> SPACER_GENERAL = new("spacerMain", "--- General ---", new dummy(), PfoFeatures.All);
	public static readonly Setting<bool> ENABLED = new("Enabled", "Turn the mod on or off.", true, PfoFeatures.All);
	public static readonly Setting<bool> AUTO_REBUILD_SELECTED_NODES = new("Auto Rebuild Selected Nodes", "When selecting ProtoFlux nodes nobody here styles (a vanilla user's, a headless host's or a saved world's, or ones built with the mod off), rebuild them so the favorited templates apply. The rebuilt visuals become yours. Nodes another modded user here styled, and nodes someone is holding, has selected or drags a wire from, are left alone.", false, PfoFeatures.Wires | PfoFeatures.Nodes);
	public static readonly Setting<bool> VERBOSE_PERMISSION_LOGGING = new("Verbose Permission Logging", "Log every ownership check.", false, PfoFeatures.Wires | PfoFeatures.Nodes);

	public static readonly Setting<dummy> SPACER_IMPULSE_VISUALIZER = new("spacerImpulseVisualizer", "--- Impulse Visualizer ---", new dummy(), PfoFeatures.ImpulseVisualizer);
	public static readonly Setting<bool> WIRE_PULSE_VISUALS = new("Wire Pulse Visuals", "Flash connectors when an impulse runs. Show a traveling indicator from the sixth row of your wire favorite, or a profile picture when no wire is favorited.", true, PfoFeatures.ImpulseVisualizer);
	public static readonly Setting<bool> WIRE_PULSE_REPORTING = new("Show Vanilla-Triggered Pulses on New PFO Wires", "Add stock nodes to supported connections you create so everyone can see when a vanilla client or headless host runs them. These nodes are saved with your graph.", false, PfoFeatures.ImpulseVisualizer);
	public static readonly Setting<bool> WIRE_PULSE_SEQUENTIAL = new("Sequential Wire Pulses", "Animate each execution through connected nodes in order. Only the visual timing changes. ProtoFlux still executes immediately.", true, PfoFeatures.ImpulseVisualizer);
	public static readonly Setting<float> WIRE_PULSE_DURATION = new("Wire Pulse Duration", "Seconds for a pulse indicator to cross a wire (0.1 to 5).", 2f, PfoFeatures.ImpulseVisualizer);
	public static readonly Setting<int> WIRE_PULSES_PER_WIRE = new("Wire Pulses Per Wire", "The most pulse indicators on one wire at once (1 to 32). A fast loop shows this many, evenly spaced. A higher number puts them closer together.", 8, PfoFeatures.ImpulseVisualizer);
	public static readonly Setting<bool> WIRE_PULSE_PROFILE_PICTURE = new("Wire Pulse Profile Picture", "Prefer the picture of whoever ran the impulse even with a wire favorite. Without a wire favorite, pictures are automatic. Everyone sees the pictures on shared pulses.", false, PfoFeatures.ImpulseVisualizer);

	public static readonly Setting<dummy> SPACER_WIRES = new("spacerWires", "--- Wires ---", new dummy(), PfoFeatures.Wires);
	public static readonly Setting<float> CONNECTOR_HEIGHT = new("Connector Height", "Size of node connectors as a share of their full size (0.25 to 1). Wires, tube wires and tube connectors get as thick as the thinner of the connectors they plug into.", 1f, PfoFeatures.Wires);
	public static readonly Setting<float2> SCROLL_SPEED = new("Scroll Speed", "How fast the wire texture scrolls (X,Y). Input wires run the other way along the wire.", new float2(-0.5f, 0f), PfoFeatures.Wires);
	public static readonly Setting<float2> SCROLL_REPEAT = new("Scroll Repeat Interval", "How far the wire texture scrolls before it repeats (X,Y).", new float2(1f, 1f), PfoFeatures.Wires);

	public static readonly Setting<dummy> SPACER_NODES = new("spacerNodes", "--- Nodes ---", new dummy(), PfoFeatures.Nodes);
	public static readonly Setting<bool> NODE_TYPE_COLORS = new("Node Type Colors", "Color the category text and the template's Type Color, Type Hue and Type Contrast slots by node type. Turn off to keep the template's category color and omit those slots.", true, PfoFeatures.Nodes);
	public static readonly Setting<bool> TYPE_NAME_ON_TITLE_HOVER = new("Type Name On Title Hover", "Pointing at the title bar of a node you built shows its type name instead of its title, e.g. ValueMultiplex<float> for Multiplex. Everyone in the session sees it.", true, PfoFeatures.Nodes);
	public static readonly Setting<bool> SELECTION_OUTLINE = new("Selection Outline", "Show a private animated 3D outline around the nodes you select, whoever owns them.", true, PfoFeatures.Nodes);

	public static readonly Setting<dummy> SPACER_SOUNDS = new("spacerSounds", "--- Sounds ---", new dummy(), PfoFeatures.Sounds);
	public static readonly Setting<bool> WIRE_SOUNDS = new("Wire Sounds", "Play sounds from your favorite pack when you grab, connect or cut a wire.", true, PfoFeatures.Sounds);
	public static readonly Setting<bool> WIRE_DRAG_SOUNDS = new("Wire Drag Sounds", "Play a sound while extending or shortening a dragged wire. Needs Wire Sounds.", true, PfoFeatures.Sounds);
	public static readonly Setting<bool> NODE_SOUNDS = new("Node Sounds", "Play sounds from your favorite pack when you create, grab, release, delete or select a node.", true, PfoFeatures.Sounds);
	public static readonly Setting<bool> INTERFACE_SOUNDS = new("Interface Sounds", "Play sounds for the buttons and check boxes on nodes.", true, PfoFeatures.Sounds);
	public static readonly Setting<bool> OTHERS_HEAR_SOUNDS = new("Others Hear Sounds", "Others around you hear your interaction sounds too, with or without the mod. Off keeps them to yourself.", true, PfoFeatures.Sounds);
	public static readonly Setting<float> AUDIO_VOLUME = new("Audio Volume", "Volume of the mod's sounds.", 1f, PfoFeatures.Sounds);
	public static readonly Setting<float> AUDIO_MIN_DISTANCE = new("Audio Min Distance", "Distance within which the sounds play at full volume.", 0.1f, PfoFeatures.Sounds);
	public static readonly Setting<float> AUDIO_MAX_DISTANCE = new("Audio Max Distance", "Distance at which the sounds' falloff ends.", 25f, PfoFeatures.Sounds);

	public static readonly Setting<dummy> SPACER_PARTICLES = new("spacerParticles", "--- Particles ---", new dummy(), PfoFeatures.Particles);
	public static readonly Setting<bool> PARTICLES = new("Particles", "Play the favorited particle template's effects when you take, connect or cut a wire, spawn or delete a node, and where the impulses your client runs light up a connector. Everyone in the session sees them, with or without the mod.", true, PfoFeatures.Particles);
}

// Modules read settings only through this class, so module code never references the mod loader.
public sealed class PfoConfiguration {
	private static int version;
	private readonly ModConfiguration native;

	internal PfoConfiguration(ModConfiguration native) {
		this.native = native;
		Invalidate();
		if (native != null) native.OnThisConfigurationChanged += _ => Invalidate();
	}

	internal static void Invalidate() => Interlocked.Increment(ref version);

	// Official RML raises no change event for Unset, and its key-level OnChanged throws for it.
	// MonkeyLoader's bridge raises the normal event inside Unset, so the change is forwarded here only when none arrived.
	[HarmonyPatch(typeof(ModConfiguration), nameof(ModConfiguration.Unset))]
	private static class UnsetPatch {
		private static void Prefix() => ChangeRaised = false;

		private static void Postfix(ModConfigurationKey __0, bool __result) {
			Invalidate();
			if (__result && !ChangeRaised) SettingChanged(__0);
		}
	}

	// Hot paths read settings every frame, so a value is cached until any setting changes.
	public T GetValue<T>(Setting<T> setting) {
		if (!setting.Available) return setting.Default();
		int current = Volatile.Read(ref version);
		var cache = setting.Cache;
		if (cache != null && cache.Version == current) return cache.Value;
		T value = native.GetValue(setting.Key);
		setting.Cache = new(value, current);
		return value;
	}
}

public abstract class Setting(string name, PfoFeatures features) {
	private static Setting[] all;

	public string Name { get; } = name;
	public PfoFeatures Features { get; } = features;
	internal bool Available => ModuleHost.Has(Features);
	internal abstract ModConfigurationKey NativeKey { get; }

	// Collected on first use, by which time the static setting fields of ProtoFluxOverhaul are initialized.
	internal static Setting[] All => all ??= typeof(ProtoFluxOverhaul).GetFields(BindingFlags.Public | BindingFlags.Static)
		.Where(member => typeof(Setting).IsAssignableFrom(member.FieldType)).Select(member => (Setting)member.GetValue(null)).ToArray();
}

public sealed class Setting<T>(string name, string description, T defaultValue, PfoFeatures features) : Setting(name, features) {
	internal sealed class Snapshot(T value, int version) {
		internal readonly T Value = value;
		internal readonly int Version = version;
	}

	// The loader takes the default as a function. Making it here spares each setting declaration a lambda.
	internal readonly Func<T> Default = () => defaultValue;
	internal volatile Snapshot Cache;
	private ModConfigurationKey<T> key;

	// Made on first use, which is after module discovery, so Available is known. An absent module's key still loads and
	// saves but is hidden.
	internal ModConfigurationKey<T> Key => key ??= new(Name, description, Default, internalAccessOnly: !Available);
	internal override ModConfigurationKey NativeKey => Key;
}

internal static class LiveWorlds {
	internal static void ForEach(Action<World> action, bool immediately = false) {
		var worlds = new List<World>();
		Engine.Current?.WorldManager?.GetWorlds(worlds);
		foreach (var world in worlds) {
			world.RunSynchronously(() => {
				if (world.IsDisposed || world.IsDestroyed) return;
				// With immediately set this runs inline, where an exception would end the loop over the other worlds.
				try {
					action(world);
				} catch (Exception e) {
					Logger.Error("World update failed", e);
				}
			}, immediately);
		}
	}
}

internal static class Logger {
	internal static void ErrorOnce(ref int reported, string message, Exception error) {
		if (Interlocked.Exchange(ref reported, 1) == 0) Error(message, error);
	}

	// The loaders name the mod after the first stack frame from a registered mod, and only the host is registered. So
	// this must not be inlined into a module (NoInlining), nor the loader's log method into this (NoOptimization).
	[MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
	internal static void Error(string message, Exception e) =>
		ResoniteMod.Error(e == null ? message : message + "\n" + e);

	[MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
	internal static void Warn(string message) => ResoniteMod.Warn(message);

	// For lines the user turned on with a setting. ResoniteMod.Debug would drop them unless the loader's own log level
	// is raised too, so they go out through Msg.
	[MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
	internal static void Debug(string message) => ResoniteMod.Msg("[DEBUG] " + message);
}
