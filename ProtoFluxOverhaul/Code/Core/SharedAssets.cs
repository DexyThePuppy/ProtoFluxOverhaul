using Elements.Assets;

using Renderite.Shared;

namespace ProtoFluxOverhaul;

// Assets under __TEMP/ProtoFluxOverhaul/<user> outlive their creator. World saves keep referenced
// assets under Assets/From Nonpersistent.
internal static class SharedAssets {
	private sealed class WorldAssets {
		internal User User;
		internal string ID, Suffix;
		internal readonly Dictionary<string, string> Names = new();
		// A key is present after the first request. Its value is what this client created, if anything.
		internal readonly Dictionary<string, Component> Requested = new();
	}

	private static readonly ConditionalWeakTable<World, WorldAssets> Worlds = new();

	internal static Slot GetUserAssetsSlot(World world, string folder) => GetUserSlot(world).FindChildOrAdd(folder, false);

	private static int reportedForeignBlock;

	// A hook can run inside another user's or a local allocation block. Shared assets
	// created there can get duplicate IDs. Defer creation until our own block resumes.
	internal static bool InOwnBlock(World world, string what) {
		byte user;
		try {
			world.ReferenceController.PeekID().ExtractIDs(out _, out user);
		} catch (InvalidOperationException) {
			user = byte.MaxValue;
		}
		if (user == (world.LocalUser?.AllocationID ?? 0)) return true;
		if (Volatile.Read(ref reportedForeignBlock) == 0)
			Logger.ErrorOnce(ref reportedForeignBlock, $"Deferred {what} while allocating {(user == byte.MaxValue ? "local" : "another user's")} IDs.", null);
		return false;
	}

	// Whether that user's client has made its shared folder here, which only a client running the mod does.
	internal static bool HasUserSlot(User user) =>
		user is { IsRemoved: false } && user.World.RootSlot.FindChild("__TEMP")?.FindChild("ProtoFluxOverhaul")?.FindChild(user.UserName) is { } slot
			&& slot.ReferenceID.User == user.AllocationID;

	private static Slot GetUserSlot(World world) =>
		world.RootSlot.FindChildOrAdd("__TEMP", false).FindChildOrAdd("ProtoFluxOverhaul", false).FindChildOrAdd(world.LocalUser?.UserName ?? "Local", false);

	// Profile icons are automatic. A favorite can also point to an inventory record or a local import.
	internal static bool TrustedUrl(Uri uri, bool allowRecord = false) {
		if (uri is not { IsAbsoluteUri: true, UserInfo.Length: 0 } || !uri.IsWellFormedOriginalString()) return false;
		if (uri.Scheme == "https") return uri.IsDefaultPort && (uri.IdnHost == "resonite.com" ||
			uri.IdnHost.EndsWith(".resonite.com", StringComparison.OrdinalIgnoreCase));
		return (uri.Scheme == "resdb" || (allowRecord && uri.Scheme == "resrec")) && uri.Host.Length == 0 &&
			uri.AbsolutePath is [ '/', not '/', .. ] && uri.OriginalString.AsSpan(uri.Scheme.Length).StartsWith(":///");
	}

	internal static bool CanShare(World world, Uri uri, bool allowRecord = false) => TrustedUrl(uri, allowRecord) ||
		(uri is { IsAbsoluteUri: true, Scheme: "local", Host.Length: > 0, UserInfo.Length: 0 } &&
			(uri.Host == world.Engine.LocalDB.MachineID || world.GetUserByMachineId(uri.Host) != null));

	// Traveling indicators show once, even when the favorite repeats along the wire.
	internal static void ApplyTextureSettings(StaticTexture2D texture, Uri uri) {
		texture.URL.Value = uri;
		texture.FilterMode.Value = TextureFilterMode.Anisotropic;
		texture.AnisotropicLevel.Value = 16;
		texture.MipMaps.Value = true;
		texture.KeepOriginalMipMaps.Value = false;
		texture.MipMapFilter.Value = Filtering.Lanczos3;
		texture.Uncompressed.Value = true;
		texture.CrunchCompressed.Value = false;
		texture.DirectLoad.Value = true;
		texture.ForceExactVariant.Value = true;
		texture.Readable.Value = true;
		texture.PreferredFormat.Value = TextureCompression.BC3_Crunched;
		texture.PreferredProfile.Value = ColorProfile.sRGBAlpha;
		texture.WrapModeU.Value = TextureWrapMode.Clamp;
		texture.WrapModeV.Value = TextureWrapMode.Clamp;
		texture.PowerOfTwoAlignThreshold.Value = 0.05f;
	}

	private static string UserKey(WorldAssets keys, User user, string key) {
		// Reuse assets across rejoins. Guests only have an ID for this session.
		var id = user?.UserID;
		if (keys.Suffix == null || keys.User != user || keys.ID != id) {
			keys.User = user;
			keys.ID = id;
			keys.Suffix = "_" + (id ?? user?.ReferenceID.ToString() ?? "Local");
			keys.Names.Clear();
		}
		if (!keys.Names.TryGetValue(key, out string name)) keys.Names.Add(key, name = key + keys.Suffix);
		return name;
	}

	// apply is true the first time this process asks for a key, and the caller then writes the values. That way a world
	// saved with an older version of the mod gets the current ones.
	internal static T GetShared<T>(World world, string key, string folder, out bool apply) where T : Component, new() {
		var assets = Worlds.GetOrCreateValue(world);
		var sharedKey = UserKey(assets, world.LocalUser, key);
		var requested = assets.Requested;
		apply = requested.TryAdd(sharedKey, null);
		if (world.KeyOwner(sharedKey) is T shared) return shared;
		var earlier = requested[sharedKey];
		if (earlier is T { IsRemoved: false } kept) return kept;
		// Only reported here, since the caller needs the asset now. See InOwnBlock.
		InOwnBlock(world, "a shared " + typeof(T).Name);
		shared = GetUserAssetsSlot(world, folder).AttachComponent<T>();
		// Concurrent assignments can drop a key locally while the host keeps it. Reassigning it would add the key
		// twice on the host. A replacement only claims a key that is still listed, even if its owner is gone.
		if (earlier == null || world.Keys.Any(pair => pair.Key == sharedKey)) shared.AssignKey(sharedKey);
		requested[sharedKey] = shared;
		apply = true;
		return shared;
	}
}

// The engine uses five wire rows. A favorite can supply a sixth square for traveling impulses.
internal static class WireAtlas {
	internal static int EngineRows => ProtoFluxWireManager.WIRE_ATLAS_IMAGE_COUNT;
	internal const int IndicatorRows = 6;

	// The strip and tube builders express distance in widths or circumferences.
	// Both selection fades and moving impulses need the actual signed UV interval.
	internal static bool TryGetSpan(WireMeshBase mesh, out float start, out float span) {
		start = span = 0;
		var data = mesh?.Asset?.Data;
		if (data == null || !data.HasUV0s || data.VertexCount < 2) return false;
		var uvs = data.RawUV0s;
		start = uvs[0].x;
		span = uvs[data.VertexCount - 1].x - start;
		return float.IsFinite(start) && float.IsFinite(span) && Math.Abs(span) >= 0.001f;
	}

	// A wire point can briefly hold two wires from different clients. Use each wire's own parts.
	internal static MeshRenderer Renderer(ProtoFluxWireManager wire) =>
		(wire.GetSyncMember("_renderer") as SyncRef<MeshRenderer>)?.Target ?? wire.Slot.GetComponent<MeshRenderer>();

	internal static (MeshRenderer Renderer, StripeWireMesh Strip) Parts(ProtoFluxWireManager wire) => (Renderer(wire),
		(wire.GetSyncMember("_wireMesh") as SyncRef<StripeWireMesh>)?.Target ?? wire.Slot.GetComponent<StripeWireMesh>());

	// Draw the selection after the wire, and impulses after both. Coplanar alpha
	// materials in the same queue can change order when the shader variant changes.
	internal const int SelectionQueue = 3001;

	internal static UnlitMaterial Overlay(Slot slot, bool selection = false) {
		var material = slot.AttachComponent<UnlitMaterial>();
		material.BlendMode.Value = BlendMode.Alpha;
		material.Sidedness.Value = Sidedness.Double;
		material.ZWrite.Value = ZWrite.Off;
		material.OffsetFactor.Value = -1f;
		material.OffsetUnits.Value = -1f;
		material.RenderQueue.Value = selection ? SelectionQueue : SelectionQueue + 1;
		material.UseVertexColors.Value = selection;
		return material;
	}

	// The texture a wire material draws its rows from, with the scale and offset that place them.
	internal static (IAssetProvider<ITexture2D> Texture, Sync<float2> Scale, Sync<float2> Offset)? Strip(IAssetProvider<Material> material) => material switch {
		FresnelMaterial fresnel => (fresnel.FarTexture.Target, fresnel.FarTextureScale, fresnel.FarTextureOffset),
		UnlitMaterial unlit => (unlit.Texture.Target, unlit.TextureScale, unlit.TextureOffset),
		_ => null
	};
}

// The Wires module builds this tube at a connector's wire point. The Impulse Visualizer finds it here too.
internal static class ConnectorMesh {
	internal const string SlotName = "Connector Mesh";

	// The mod's slot has a TubeWireMesh. A user's slot of the same name doesn't count.
	internal static bool Is(Slot slot) => slot.Name == SlotName && slot.GetComponent<TubeWireMesh>() != null;

	internal static Slot Find(Slot wirePoint) => wirePoint?.FindChild(Is, 0);
}

// Older builds left shared clips with local IDs in __TEMP. Advance past those
// IDs on join to prevent collisions and remove leftovers in our own folder.
internal static class LocalIdRepair {
	private const float Interval = 2f;
	// Room for the leftover's own fields, which get the IDs right after it.
	private const ulong Margin = 4096;

	private static AccessTools.FieldRef<ReferenceController, ulong> localPosition;
	private static int failed;
	private static bool started;

	internal static void Start() {
		var worlds = Engine.Current?.WorldManager;
		if (started || worlds == null) return;
		started = true;
		worlds.WorldAdded += Watch;
		var existing = new List<World>();
		worlds.GetWorlds(existing);
		existing.ForEach(Watch);
	}

	private static void Watch(World world) => world.RunInSeconds(Interval, () => {
		if (world.IsDisposed || world.IsDestroyed) return;
		try {
			Repair(world);
		} catch (Exception e) {
			Logger.ErrorOnce(ref failed, "Failed to check the shared assets for leftover local IDs", e);
		}
		Watch(world);
	});

	private static void Repair(World world) {
		var root = world.RootSlot.FindChild("__TEMP")?.FindChild("ProtoFluxOverhaul");
		if (root == null) return;
		ulong highest = 0;
		var removable = new SlimList<IDestroyable>();
		var own = world.LocalUser?.UserName ?? "Local";
		foreach (var user in root.Children) Visit(user, user.Name == own, ref highest, ref removable);
		if (highest == 0) return;
		localPosition ??= AccessTools.FieldRefAccess<ReferenceController, ulong>("localAllocationPosition");
		ref ulong next = ref localPosition(world.ReferenceController);
		if (next <= highest + Margin) next = highest + Margin + 1;
		foreach (var leftover in removable) leftover.Destroy();
		if (removable.Count > 0)
			Logger.Warn($"Removed {removable.Count} shared asset leftovers with local IDs from {world.RawName}, which would have crashed the world.");
	}

	private static void Visit(Slot slot, bool mine, ref ulong highest, ref SlimList<IDestroyable> removable) {
		if (IsLocal(slot, ref highest) && mine) {
			removable.Add(slot);
			return;
		}
		foreach (var component in slot.Components)
			if (IsLocal(component, ref highest) && mine) removable.Add(component);
		foreach (var child in slot.Children) Visit(child, mine, ref highest, ref removable);
	}

	private static bool IsLocal(IWorldElement element, ref ulong highest) {
		element.ReferenceID.ExtractIDs(out ulong position, out byte user);
		if (user != byte.MaxValue) return false;
		if (position > highest) highest = position;
		return true;
	}
}
