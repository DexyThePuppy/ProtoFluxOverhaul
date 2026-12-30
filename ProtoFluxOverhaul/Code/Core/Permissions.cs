using Renderite.Shared;

using IdUtil = SkyFrost.Base.IdUtil;
using OwnerType = SkyFrost.Base.OwnerType;

namespace ProtoFluxOverhaul;

internal static class Permissions {
	// The last id the host had allocated when a saved world finished loading. Only kept for worlds the host doesn't own.
	private static readonly ConditionalWeakTable<World, StrongBox<ulong>> Loaded = new();

	private static bool IsPermissionLoggingEnabled => Config?.GetValue(VERBOSE_PERMISSION_LOGGING) == true;

	// Only the user who allocated an element styles it. If everyone did, the clients would fight over its synced fields.
	// When the slot's allocating user has left, the component's allocator counts instead.
	internal static bool HasPermission(Component component) {
		var local = component.LocalUser;
		// A headless host styles nothing, so what it loads or spawns stays as saved. The mod doesn't even start on a
		// headless. This check is for a client whose head device is Headless.
		if (local == null || local.HeadDevice == HeadOutputDevice.Headless) return false;
		// Editing a saved node template must not reapply the current favorite to its sample.
		if (component is ProtoFluxNodeVisual && component.Slot.Parent?.Tag == FavoriteTemplates.Tag(TemplateKind.Node)) return false;
		bool allowed = IsAllocatedBy(component.Slot, local)
			|| (IsAllocatedBy(component, local) && component.Slot.GetAllocatingUser() == null);
		if (IsPermissionLoggingEnabled) {
			var owner = component.Slot.GetAllocatingUser() ?? component.GetAllocatingUser();
			Logger.Debug($"Permission {(allowed ? "granted" : "denied")} for {component.GetType().Name} on {component.Slot.ReferenceID}, owner {owner?.UserName ?? "none"}");
		}
		return allowed;
	}

	// A wire on a connector belongs to whoever built its node while that user is in the session, also on list elements
	// someone else added. A wire being dragged sits one level deeper and belongs to whoever drags it.
	internal static Component WireOwner(ProtoFluxWireManager wire) =>
		wire.Slot.Parent?.GetComponent<ProtoFluxElementProxy>()?.Slot.GetComponentInParents<ProtoFluxNodeVisual>() is { } visual
			&& visual.Slot.GetAllocatingUser() != null ? visual : wire;

	// Feedback such as sounds and particles belongs to whoever holds the tool, not to whoever allocated what it touches.
	// The tool's update hooks run on every other client too, so they need this check.
	internal static bool IsLocalTool(Tool tool) =>
		!tool.IsRemoved && (tool.ActiveHandler?.IsOwnedByLocalUser ?? tool.IsUnderLocalUser);

	internal static bool IsLocalSelection(SyncRefList<ProtoFluxNodeVisual> list) =>
		!list.IsRemoved && list.Parent is ProtoFluxTool tool && IsLocalTool(tool);

	// A borrowed tool may still contain someone else's picks. Allocation IDs can be reused after a guest leaves.
	internal static bool IsLocalPick(SyncRef<ProtoFluxNodeVisual> entry) =>
		!entry.IsRemoved && entry.ReferenceID != RefID.Null && entry.World.LocalUser is { IsRemoved: false } user &&
		(entry.IsLocalElement || IsAllocatedBy(entry, user));

	// GetAllocatingUser() == user without the lock and LINQ lookup in World.GetUserByAllocationID, with one exception.
	// The host allocates everything a saved world loads with, but in someone else's world that doesn't count as its own.
	private static bool IsAllocatedBy(IWorldElement element, User user) {
		element.ReferenceID.ExtractIDs(out ulong position, out byte allocation);
		if (allocation != user.AllocationID || position < user.AllocationIDStart) return false;
		return allocation != 0 || !Loaded.TryGetValue(element.World, out var loaded) || position > loaded.Value;
	}

	[HarmonyPatch(typeof(World), nameof(World.Load))]
	private static class LoadPatch {
		private static bool Prepare() => ModuleHost.Has(PfoFeatures.Wires | PfoFeatures.Nodes);

		private static void Postfix(World __instance) {
			try {
				if (Own(__instance.Engine, __instance.CorrespondingRecord?.OwnerId)) return;
				Loaded.AddOrUpdate(__instance, new StrongBox<ulong>(__instance.ReferenceController.GetLatestPosition(0)));
			} catch (Exception e) {
				Logger.Error("Failed to record what a saved world loaded with", e);
			}
		}

		// The local user's account, this machine (the Local Home) or a group they are in. A world with no record is new.
		private static bool Own(Engine engine, string owner) => owner == null || IdUtil.GetOwnerType(owner) switch {
			OwnerType.User => owner == engine.Cloud.CurrentUserID,
			OwnerType.Machine => owner == engine.LocalDB.LocalOwnerID,
			OwnerType.Group => engine.Cloud.Groups.IsCurrentUserMemberOfGroup(owner),
			_ => false
		};
	}
}

// Marks the node visuals a modded user built and styles, so other modded users leave them alone. Has reads the tag,
// which is saved, seen by everyone and names who styled the node. Here only knows the visuals this client styled.
[HarmonyPatch(typeof(ProtoFluxNodeVisual))]
internal static class StyleTag {
	private const string Name = "ProtoFluxOverhaul";
	private const string OwnerPrefix = Name + " U-";
	private static readonly ConditionalWeakTable<Slot, object> Styled = new();

	internal static bool Has(Slot slot) => slot.Tag == Name || HasOwner(slot.Tag);
	internal static bool Here(Slot slot) => Styled.TryGetValue(slot, out _);

	private static bool HasOwner(string tag) {
		if (tag == null || !tag.StartsWith(OwnerPrefix, StringComparison.Ordinal) || tag.Length == OwnerPrefix.Length) return false;
		foreach (char c in tag.AsSpan(OwnerPrefix.Length)) {
			if (char.IsWhiteSpace(c) || char.IsControl(c)) return false;
		}
		return true;
	}

	// The user in the session the tag names. A bare tag names nobody.
	internal static User Owner(Slot slot) {
		var tag = slot.Tag;
		if (!HasOwner(tag)) return null;
		var id = tag.AsSpan(Name.Length + 1);
		foreach (var user in slot.World.AllUsers)
			if (id.SequenceEqual(user.UserID)) return user;
		return null;
	}

	// The tag names that user. A bare tag also counts. It predates named tags or comes from a guest without a user id.
	internal static bool By(Slot slot, User user) => slot.Tag is { } tag && (tag == Name || tag == TagFor(user));

	internal static void Add(Slot slot) {
		if (string.IsNullOrEmpty(slot.Tag) || Has(slot)) slot.Tag_Field.Assign(TagFor(slot.World.LocalUser));
		Styled.AddOrUpdate(slot, null);
	}

	// A copy, a spawned item or a loaded world carries its maker's name until its modded allocator claims it. Bare tags
	// stay as they are.
	internal static void Claim(Slot slot) {
		if (HasOwner(slot.Tag)) slot.Tag_Field.Assign(TagFor(slot.World.LocalUser));
	}

	internal static void ForEachHere(World world, Action<Slot> action) {
		foreach (var (slot, _) in Styled) {
			if (slot.World == world && !slot.IsRemoved) action(slot);
		}
	}

	private static string TagFor(User user) => user?.UserID is { Length: > 0 } id ? Name + " " + id : Name;

	private static bool Prepare() => ModuleHost.Has(PfoFeatures.Wires | PfoFeatures.Nodes);

	[HarmonyPostfix, HarmonyPatch("OnStart")]
	private static void Loaded(ProtoFluxNodeVisual __instance) => Mark(__instance, built: false);

	[HarmonyPostfix, HarmonyPatch("BuildUI")]
	private static void Built(ProtoFluxNodeVisual __instance) => Mark(__instance, built: true);

	private static void Mark(ProtoFluxNodeVisual visual, bool built) {
		if (!Config.GetValue(ENABLED)) return;
		try {
			if (!Permissions.HasPermission(visual)) return;
			if (built) Add(visual.Slot);
			else Claim(visual.Slot);
		} catch (Exception e) {
			Logger.Error("Failed to mark node ownership", e);
		}
	}
}
