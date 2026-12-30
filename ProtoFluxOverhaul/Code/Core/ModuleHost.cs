using System.Collections;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;

using ResoniteModLoader;

namespace ProtoFluxOverhaul;

[Flags]
public enum PfoFeatures { None = 0, ImpulseVisualizer = 1, Wires = 2, Nodes = 4, Sounds = 8, Particles = 16, All = 31 }

public interface IPfoModule {
	PfoFeatures Feature { get; }
	void Initialize();
	void ConfigurationChanged(Setting setting) { }
}

public static class ModuleHost {
	private const string PayloadPrefix = "ProtoFluxOverhaul.Payload.";
	private static readonly string[] ModuleIds = Enum.GetValues<PfoFeatures>()
		.Where(feature => BitOperations.IsPow2((uint)feature)).Select(feature => feature.ToString()).ToArray();
	private static bool discovered;

	public static IReadOnlyList<IPfoModule> Modules { get; private set; } = [];
	public static PfoFeatures Features { get; private set; }

	public static bool Has(PfoFeatures feature) => (Features & feature) != 0;

	internal static IEnumerable<string> Packages(string directory) =>
		ModuleIds.Select(id => Path.Combine(directory, "ProtoFluxOverhaul_" + id + ".dll")).Where(File.Exists);

	public static void Discover(string hostPath = null) {
		if (discovered) return;
		var host = typeof(ModuleHost).Assembly;
		var hostName = host.GetName();
		hostPath = Path.GetFullPath(hostPath ?? host.Location);
		// A ProtoFluxOverhaul.dll left over from 1.5.2 or earlier would run as a second mod next to these. It can carry
		// the same version number, so it is told apart by its module version id.
		string directory = Path.GetDirectoryName(hostPath);
		string old = Path.Combine(directory, "ProtoFluxOverhaul.dll");
		if (!string.Equals(old, hostPath, StringComparison.OrdinalIgnoreCase) && File.Exists(old) && Mvid(old) != host.ManifestModule.ModuleVersionId)
			throw new InvalidDataException("Remove the old ProtoFluxOverhaul.dll from " + directory + ": it would style everything a second time.");
		var payloads = new Dictionary<string, (byte[] Bytes, string Package)>(StringComparer.Ordinal);
		foreach (string package in Packages(directory).Append(hostPath).Distinct(StringComparer.OrdinalIgnoreCase)) {
			try {
				ReadPayloads(package, hostName, host.ManifestModule.ModuleVersionId, payloads);
			} catch (BadImageFormatException e) {
				throw new InvalidDataException("Not a ProtoFluxOverhaul module: " + package, e);
			}
		}
		if (payloads.Count == 0)
			throw new InvalidDataException("No ProtoFluxOverhaul module was found. Install the ProtoFluxOverhaul_<module>.dll files from the release.");

		var modules = new List<IPfoModule>();
		var features = PfoFeatures.None;
		var context = AssemblyLoadContext.GetLoadContext(host);
		foreach (string id in ModuleIds) {
			if (!payloads.TryGetValue(id, out var payload)) continue;
			using var stream = new MemoryStream(payload.Bytes, writable: false);
			Assembly assembly;
			try {
				assembly = context.LoadFromStream(stream);
			} catch (BadImageFormatException e) {
				// A damaged payload inside an intact package only shows when it loads.
				throw new InvalidDataException("Not a ProtoFluxOverhaul module: " + payload.Package, e);
			}
			if (assembly.GetName().Name != "ProtoFluxOverhaul_" + id)
				throw new InvalidDataException("Incorrect payload identity for " + id + ": " + payload.Package);
			var type = assembly.GetType("ProtoFluxOverhaul." + id + "Module", throwOnError: true);
			var module = (IPfoModule)Activator.CreateInstance(type);
			if (module.Feature.ToString() != id) throw new InvalidDataException("Incorrect module identity: " + id);
			modules.Add(module);
			features |= module.Feature;
		}
		Modules = modules.AsReadOnly();
		Features = features;
		discovered = true;
	}

	private static void ReadPayloads(string package, AssemblyName hostName, Guid build, Dictionary<string, (byte[] Bytes, string Package)> payloads) {
		using var stream = File.OpenRead(package);
		using var pe = new PEReader(stream);
		if (!pe.HasMetadata) throw new InvalidDataException("Not a ProtoFluxOverhaul module: " + package);
		var metadata = pe.GetMetadataReader();
		var definition = metadata.GetAssemblyDefinition();
		if (metadata.GetString(definition.Name) != hostName.Name || definition.Version != hostName.Version)
			throw new InvalidDataException("ProtoFluxOverhaul modules must be from the same release: " + package);
		if (metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != build)
			throw new InvalidDataException("ProtoFluxOverhaul modules must be from the same build. Replace all installed modules together: " + package);
		foreach (var handle in metadata.ManifestResources) {
			var resource = metadata.GetManifestResource(handle);
			string name = metadata.GetString(resource.Name);
			if (!resource.Implementation.IsNil || !name.StartsWith(PayloadPrefix, StringComparison.Ordinal)) continue;
			string id = name[PayloadPrefix.Length..];
			if (!ModuleIds.Contains(id)) throw new InvalidDataException("Unknown module: " + id);
			int offset = checked((int)resource.Offset);
			var resources = pe.PEHeaders.CorHeader.ResourcesDirectory;
			var reader = pe.GetSectionData(resources.RelativeVirtualAddress).GetReader(offset, resources.Size - offset);
			var bytes = reader.ReadBytes(reader.ReadInt32());
			if (payloads.TryGetValue(id, out var existing) && !existing.Bytes.AsSpan().SequenceEqual(bytes))
				throw new InvalidDataException("Conflicting copies of module " + id);
			payloads[id] = (bytes, package);
		}
	}

	// A file that isn't a readable assembly gives Guid.Empty, which matches no build, so it is reported as an old DLL.
	private static Guid Mvid(string path) {
		try {
			using var stream = File.OpenRead(path);
			using var pe = new PEReader(stream);
			if (!pe.HasMetadata) return Guid.Empty;
			var metadata = pe.GetMetadataReader();
			return metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
		} catch (BadImageFormatException) {
			return Guid.Empty;
		}
	}
}

internal static class ModulePatches {
	internal static readonly Harmony Hooks = new("com.Dexy.ProtoFluxOverhaul");

	// A renamed engine type can break one patch without disabling the whole feature.
	internal static void PatchEach(IPfoModule module = null) {
		var assembly = module?.GetType().Assembly ?? typeof(ModulePatches).Assembly;
		foreach (var type in AccessTools.GetTypesFromAssembly(assembly)) {
			try {
				if (type.IsDefined(typeof(HarmonyPatch), false)) Hooks.CreateClassProcessor(type).Patch();
			} catch (Exception e) {
				Logger.Error($"{assembly.GetName().Name}: skipping incompatible patch {type.Name}", e);
			}
		}
	}

	// All packages share one Harmony ID. A failed module can share a target with a healthy one.
	internal static void Unpatch(Assembly assembly) {
		foreach (var method in Hooks.GetPatchedMethods().ToArray()) {
			if (Harmony.GetPatchInfo(method) is not { } info) continue;
			foreach (var patch in info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers))
				if (patch.owner == Hooks.Id && patch.PatchMethod.Module.Assembly == assembly)
					Hooks.Unpatch(method, patch.PatchMethod);
		}
	}
}

// Every ProtoFluxOverhaul_*.dll carries the same host assembly, and a loader registers each file as a mod of its own.
// These hooks fold the copies into one mod with one shared config file.
internal static class LoaderCoalescing {
	private static readonly object Gate = new();
	private static readonly Assembly HostAssembly = typeof(LoaderCoalescing).Assembly;
	private static bool installed;
	private static bool headersChecked;
	private static PropertyInfo bridgeAssembly;
	private static FieldInfo bridgeAssemblyLookup;
	private static PropertyInfo bridgeOwner;
	private static PropertyInfo bridgeRegularMods;

	internal static void Install() {
		lock (Gate) {
			if (installed) return;
			string directory = Path.GetDirectoryName(HostAssembly.Location);
			bool combine = string.IsNullOrEmpty(directory) || ModuleHost.Packages(directory).Skip(1).Any();
			var loader = typeof(ResoniteMod).Assembly;
			try {
				var bridgeMod = loader.GetType("ResoniteModLoader.RmlMod");
				if (bridgeMod == null) InstallOfficial(loader, combine);
				else if (combine) InstallBridge(bridgeMod);
				installed = true;
			} catch (Exception e) {
				ModulePatches.Unpatch(HostAssembly);
				throw new NotSupportedException($"ProtoFluxOverhaul cannot safely combine module DLLs with {loader.FullName}. " +
					"Update ProtoFluxOverhaul, or install a single ProtoFluxOverhaul_*.dll until it supports this loader.", e);
			}
		}
	}

	private static void InstallOfficial(Assembly loader, bool combine) {
		// Official RML names the config file after the DLL, so even a single module needs the shared path.
		var configPath = AccessTools.DeclaredMethod(typeof(ModConfiguration), "GetModConfigPath", [typeof(ResoniteModBase)]);
		if (configPath != null && configPath.ReturnType == typeof(string))
			ModulePatches.Hooks.Patch(configPath, postfix: Method(nameof(SharedConfigPath)));
		else if (combine)
			throw new MissingMethodException("The official RML config-path contract changed.");
		if (!combine) return;
		var loaderType = loader.GetType("ResoniteModLoader.ModLoader", throwOnError: true);
		var initialize = AccessTools.DeclaredMethod(loaderType, "InitializeMod");
		if (initialize == null || initialize.ReturnType != typeof(ResoniteMod) || initialize.GetParameters().Length != 1 ||
			AccessTools.Property(initialize.GetParameters()[0].ParameterType, "Assembly")?.PropertyType != typeof(Assembly))
			throw new MissingMethodException("The official RML InitializeMod(AssemblyFile) contract changed.");
		ModulePatches.Hooks.Patch(initialize, prefix: Method(nameof(SkipRepeatedHost)));
	}

	private static void SharedConfigPath(ResoniteModBase __0, ref string __result) {
		if (!ReferenceEquals(__0.GetType().Assembly, HostAssembly)) return;
		__result = Path.Combine(Path.GetDirectoryName(__result), "ProtoFluxOverhaul.json");
		// The first lookup is the one RML makes right before it reads the file.
		if (!headersChecked) {
			headersChecked = true;
			DropNullHeaders(__result);
		}
	}

	// RML serializes edited headers as null and rejects the whole file on reload. Drop only these null
	// spacers.
	private static void DropNullHeaders(string path) {
		try {
			if (!File.Exists(path) || JsonNode.Parse(File.ReadAllText(path))?["values"] is not JsonObject values) return;
			bool changed = false;
			foreach (var setting in Setting.All) {
				if (setting is Setting<dummy> && values.TryGetPropertyValue(setting.Name, out var value) && value == null)
					changed |= values.Remove(setting.Name);
			}
			if (changed) File.WriteAllText(path, values.Root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
		} catch (Exception e) {
			Logger.Warn($"Failed to check {path} for empty section headers: {e.Message}");
		}
	}

	// Install runs inside the first host's InitializeMod. Later files that resolve to the same assembly are skipped.
	private static bool SkipRepeatedHost(object __0) =>
		!ReferenceEquals(AccessTools.Property(__0.GetType(), "Assembly").GetValue(__0), HostAssembly);

	private static void InstallBridge(Type bridgeMod) {
		var bridgeConstructor = bridgeMod.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
			.SingleOrDefault(constructor => constructor.GetParameters() is var parameters && parameters.Length == 2 &&
				parameters[0].ParameterType.FullName == "MonkeyLoader.MonkeyLoader" && parameters[1].ParameterType == typeof(Assembly));
		bridgeAssemblyLookup = AccessTools.DeclaredField(bridgeMod, "AssemblyLookupMap");
		bridgeAssembly = AccessTools.DeclaredProperty(bridgeMod, "Assembly");
		bridgeOwner = AccessTools.Property(typeof(ResoniteMod), "Mod");
		if (bridgeConstructor == null || bridgeAssembly?.PropertyType != typeof(Assembly) || bridgeAssemblyLookup == null || bridgeOwner == null ||
			!typeof(IDictionary).IsAssignableFrom(bridgeAssemblyLookup.FieldType))
			throw new MissingMemberException("The MonkeyLoader RML bridge registration contract changed.");

		var monkeyLoader = bridgeConstructor.GetParameters()[0].ParameterType;
		var modBase = bridgeMod.BaseType;
		bridgeRegularMods = AccessTools.Property(monkeyLoader, "RegularMods");
		var addMod = AccessTools.DeclaredMethod(monkeyLoader, "AddMod", [modBase]);
		var runMods = AccessTools.DeclaredMethod(monkeyLoader, "RunMods", [modBase.MakeArrayType()]);
		if (addMod == null || runMods == null || bridgeRegularMods == null)
			throw new MissingMethodException("MonkeyLoader's AddMod/RunMods contract changed.");

		// Discovery may already be executing optimized code when the first host is constructed.
		// Hook the next wrapper's constructor directly, before it inserts the same assembly a second time.
		ModulePatches.Hooks.Patch(bridgeConstructor, transpiler: Method(nameof(ShareBridgeRegistration)));
		ModulePatches.Hooks.Patch(addMod, prefix: Method(nameof(SkipRepeatedAdd)));
		ModulePatches.Hooks.Patch(runMods, prefix: Method(nameof(RunOnce)));
	}

	private static IEnumerable<CodeInstruction> ShareBridgeRegistration(IEnumerable<CodeInstruction> instructions) {
		var add = AccessTools.DeclaredMethod(typeof(Dictionary<Assembly, ResoniteMod>), "Add", [typeof(Assembly), typeof(ResoniteMod)]);
		var config = AccessTools.DeclaredMethod(typeof(ResoniteModBase), nameof(ResoniteMod.GetConfiguration), Type.EmptyTypes);
		int adds = 0, configs = 0;
		foreach (var instruction in instructions) {
			if (instruction.Calls(add)) {
				instruction.opcode = OpCodes.Call;
				instruction.operand = AccessTools.DeclaredMethod(typeof(LoaderCoalescing), nameof(RegisterAssembly));
				adds++;
			} else if (instruction.Calls(config)) {
				instruction.opcode = OpCodes.Call;
				instruction.operand = AccessTools.DeclaredMethod(typeof(LoaderCoalescing), nameof(BridgeConfiguration));
				configs++;
			}
			yield return instruction;
		}
		if (adds != 1 || configs != 1)
			throw new NotSupportedException($"Expected one assembly registration and one configuration lookup in the bridge constructor, found {adds} and {configs}.");
	}

	private static void RegisterAssembly(Dictionary<Assembly, ResoniteMod> mods, Assembly assembly, ResoniteMod mod) {
		if (!ReferenceEquals(assembly, HostAssembly) || !mods.ContainsKey(assembly)) mods.Add(assembly, mod);
	}

	private static ModConfiguration BridgeConfiguration(ResoniteMod mod) =>
		(mod is ProtoFluxOverhaul ? RegisteredHost() : mod).GetConfiguration();

	private static ResoniteMod RegisteredHost() =>
		(ResoniteMod)((IDictionary)bridgeAssemblyLookup.GetValue(null))[HostAssembly];

	private static bool ExtraWrapper(object wrapper) =>
		bridgeAssembly.DeclaringType.IsInstanceOfType(wrapper) &&
		ReferenceEquals(bridgeAssembly.GetValue(wrapper), HostAssembly) &&
		!ReferenceEquals(wrapper, bridgeOwner.GetValue(RegisteredHost()));

	private static bool SkipRepeatedAdd(object __instance, object __0) {
		if (!ExtraWrapper(__0)) return true;
		object owner = bridgeOwner.GetValue(RegisteredHost());
		if (!((IEnumerable)bridgeRegularMods.GetValue(__instance)).Cast<object>().Any(mod => ReferenceEquals(mod, owner)))
			throw new InvalidOperationException("ProtoFluxOverhaul failed to register earlier. See the first loader error.");
		return false;
	}

	private static void RunOnce(object[] __args) {
		if (__args[0] is not Array mods || !mods.Cast<object>().Any(ExtraWrapper)) return;
		var retained = mods.Cast<object>().Where(mod => !ExtraWrapper(mod)).ToArray();
		var batch = Array.CreateInstance(mods.GetType().GetElementType(), retained.Length);
		Array.Copy(retained, batch, retained.Length);
		__args[0] = batch;
	}

	private static HarmonyMethod Method(string name) => new(AccessTools.DeclaredMethod(typeof(LoaderCoalescing), name));
}
