using System.Numerics;

using Mono.Cecil;

if (args.Length < 4)
	throw new ArgumentException("Usage: ProtoFluxOverhaul.Build <host DLL> <module directory> <full directory> <payload DLL> [payload DLL ...]");

string hostPath = Path.GetFullPath(args[0]);
string outputDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[1]));
string fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[2]));
if (fullDirectory.Equals(outputDirectory, StringComparison.OrdinalIgnoreCase) ||
	Path.Combine(fullDirectory, "ProtoFluxOverhaul.dll").Equals(hostPath, StringComparison.OrdinalIgnoreCase))
	throw new ArgumentException("Keep the full DLL separate from the individual modules and the input host.");
using var full = ReadHost();
if (full.Name.Name != "ProtoFluxOverhaul")
	throw new InvalidOperationException("The host assembly must be named ProtoFluxOverhaul: the config file is named after it.");
var version = full.MainModule.GetType("ProtoFluxOverhaul.ProtoFluxOverhaul").Properties.Single(p => p.Name == "Version");
if (!version.GetMethod.Body.Instructions.Any(i => i.Operand as string == full.Name.Version.ToString(3)))
	throw new InvalidOperationException("The mod version in ProtoFluxOverhaul.cs must match Directory.Build.props.");
if (full.MainModule.Resources.Any(resource => resource.Name.StartsWith("ProtoFluxOverhaul.Payload.", StringComparison.Ordinal)))
	throw new InvalidOperationException("The input host already contains a module payload.");

// Match the feature flags ModuleHost discovers, even if a project reference is missing.
var missing = full.MainModule.GetType("ProtoFluxOverhaul.PfoFeatures").Fields
	.Where(field => field.IsLiteral && field.Constant is int value && BitOperations.IsPow2(value))
	.Select(field => field.Name).ToHashSet(StringComparer.Ordinal);
var modules = new List<(string Name, EmbeddedResource Resource)>();
foreach (string argument in args.Skip(3)) {
	string payloadPath = Path.GetFullPath(argument);
	byte[] bytes = File.ReadAllBytes(payloadPath);
	using var payload = AssemblyDefinition.ReadAssembly(new MemoryStream(bytes, writable: false));
	const string prefix = "ProtoFluxOverhaul_";
	if (!payload.Name.Name.StartsWith(prefix, StringComparison.Ordinal))
		throw new InvalidOperationException("A module assembly must be named ProtoFluxOverhaul_<module>, not " + payload.Name.Name);
	string id = payload.Name.Name[prefix.Length..];
	if (!missing.Remove(id))
		throw new InvalidOperationException("Duplicate or unknown module: " + id);

	if (payload.Name.Version != full.Name.Version ||
		!payload.MainModule.AssemblyReferences.Any(reference => reference.Name == full.Name.Name && reference.Version == full.Name.Version))
		throw new InvalidOperationException($"{id} was not built against this host version.");
	if (payload.MainModule.AssemblyReferences.Any(reference => reference.Name == "ResoniteModLoader"))
		throw new InvalidOperationException($"{id} references ResoniteModLoader. Modules read settings through Core.");
	if (Path.Combine(outputDirectory, payload.Name.Name + ".dll").Equals(payloadPath, StringComparison.OrdinalIgnoreCase))
		throw new ArgumentException("Keep the module output directory separate from the input payloads.");

	modules.Add((payload.Name.Name, new EmbeddedResource("ProtoFluxOverhaul.Payload." + id, ManifestResourceAttributes.Private, bytes)));
}
if (missing.Count > 0)
	throw new InvalidOperationException("Missing modules: " + string.Join(", ", missing));

// Validate the whole set before replacing any existing packages.
foreach (var (name, resource) in modules) {
	full.MainModule.Resources.Add(resource);
	using var single = ReadHost();
	single.MainModule.Resources.Add(resource);
	WritePackage(single, outputDirectory, name);
}
WritePackage(full, fullDirectory, full.Name.Name);

AssemblyDefinition ReadHost() => AssemblyDefinition.ReadAssembly(hostPath, new ReaderParameters { InMemory = true });

static void WritePackage(AssemblyDefinition host, string directory, string name) {
	Directory.CreateDirectory(directory);
	string path = Path.Combine(directory, name + ".dll");
	// Core uses the host's MVID to recognize packages from this build.
	host.Write(path, new WriterParameters { WriteSymbols = false, DeterministicMvid = false });
	Console.WriteLine(path);
}
