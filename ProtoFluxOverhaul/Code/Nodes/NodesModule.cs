using System.Reflection;
using System.Reflection.Emit;

using FrooxEngine.UIX;

using ProtoFlux.Core;

namespace ProtoFluxOverhaul;

public sealed class NodesModule : IPfoModule {
	private int preparingImpulseType;

	public PfoFeatures Feature => PfoFeatures.Nodes;

	public void Initialize() {
		ModulePatches.PatchEach(this);
		FavoriteTemplates.OnChange(TemplateKind.Node, NodeStyle.Restyle);
		var engine = Engine.Current;
		if (engine == null) return;
		if (engine.IsReady) PrepareImpulseType();
		else engine.OnReady += PrepareImpulseType;
	}

	// The first impulse proxy constructs a Sync<ImpulseType>. Its engine coder has a large
	// generic initializer. Only its static enum metadata is needed here, never a world or slot.
	private void PrepareImpulseType() {
		if (!Config.GetValue(ENABLED) || Interlocked.Exchange(ref preparingImpulseType, 1) != 0) return;
		_ = Task.Run(static () => {
			try { _ = Coder<ImpulseType>.Default; } catch (Exception e) { Logger.Error("Could not prepare the impulse type coder", e); }
		});
	}

	public void ConfigurationChanged(Setting setting) {
		if (setting == ENABLED && Engine.Current?.IsReady == true) PrepareImpulseType();
		// Node Type Colors adds or removes the template's type color slots, and a template picked while the mod was off
		// is applied when it's turned on. A restyle renews the hover titles too.
		if (setting == NODE_TYPE_COLORS || setting == ENABLED && Config.GetValue(ENABLED)) LiveWorlds.ForEach(NodeStyle.Restyle);
		else if (setting == ENABLED || setting == TYPE_NAME_ON_TITLE_HOVER) LiveWorlds.ForEach(NodeStyle.RefreshTitles);
		if (setting == ENABLED || setting == SELECTION_OUTLINE) LiveWorlds.ForEach(SelectionBox.Refresh);
	}
}

// Changing overview mode marks each unpacked visual dirty. Once a world uses the switch,
// keep the visuals themselves so future switches needn't walk avatars, scenery and every node's UI.
[HarmonyPatch(typeof(ProtofluxUserEditSettings), "OnChanges")]
internal static class OverviewRefresh {
	private static readonly ConditionalWeakTable<World, Index> Worlds = new();

	private sealed class Index {
		private readonly HashSet<ProtoFluxNodeVisual> visuals = new();
		private ProtoFluxNodeVisual[] snapshot;

		internal Index(World world) {
			world.RootSlot.ForeachComponentInChildren<ProtoFluxNodeVisual>(Add, includeLocal: true);
			world.ComponentAdded += ComponentAdded;
		}

		private void ComponentAdded(Slot slot, Component component) {
			if (component is ProtoFluxNodeVisual visual) Add(visual);
		}

		private void Add(ProtoFluxNodeVisual visual) {
			if (visual.IsRemoved || !visuals.Add(visual)) return;
			visual.Destroyed += Remove;
			snapshot = null;
		}

		private void Remove(IDestroyable element) {
			visuals.Remove((ProtoFluxNodeVisual)element);
			snapshot = null;
		}

		internal ProtoFluxNodeVisual[] Snapshot() => snapshot ??= [.. visuals];
	}

	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) {
		var visit = SymbolExtensions.GetMethodInfo<Slot>(root =>
			root.ForeachComponentInChildren((Action<ProtoFluxNodeVisual>)null, false, false));
		var refresh = AccessTools.Method(typeof(OverviewRefresh), nameof(Visit));
		bool replaced = false;
		foreach (var instruction in instructions) {
			if (instruction.Calls(visit)) {
				instruction.opcode = OpCodes.Call;
				instruction.operand = refresh;
				replaced = true;
			}
			yield return instruction;
		}
		if (!replaced) throw new InvalidOperationException("The engine's overview traversal changed.");
	}

	private static void Visit(Slot root, Action<ProtoFluxNodeVisual> action, bool includeLocal, bool cacheItems) {
		if (!Config.GetValue(ENABLED) || root != root.World.RootSlot || includeLocal || cacheItems) {
			root.ForeachComponentInChildren(action, includeLocal, cacheItems);
			return;
		}
		foreach (var visual in Worlds.GetValue(root.World, static w => new Index(w)).Snapshot()) {
			if (visual.IsRemoved) continue;
			// A synchronized descendant can sit under a local template holder. Reparenting
			// can change its visibility without adding or removing the component.
			var slot = visual.Slot;
			while (slot != null && slot != root && !slot.IsLocalElement && !slot.IsRemoved) slot = slot.Parent;
			if (slot == root) action(visual);
		}
	}
}

// Allocation shortcuts used while the engine builds a node's UI.
internal static class NodeUiBuilderPatches {
	private static bool IsNodeBuilder(UIBuilder ui) => ui.Canvas?.Slot.GetComponent<ProtoFluxNodeVisual>() != null && Config.GetValue(ENABLED);

	// Pass the original caller as the last argument to the replacement static method.
	private static IEnumerable<CodeInstruction> ReplaceCallWithCaller(IEnumerable<CodeInstruction> instructions, MethodInfo original, MethodInfo replacement) {
		foreach (var instruction in instructions) {
			if (instruction.Calls(original)) {
				yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction);
				instruction.opcode = OpCodes.Call;
				instruction.operand = replacement;
			}
			yield return instruction;
		}
	}

	[ThreadStatic] private static World nextWorld;

	[HarmonyPatch(typeof(UIBuilder), nameof(UIBuilder.Next))]
	private static class NextSlotPatch {
		private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) {
			var add = SymbolExtensions.GetMethodInfo<Slot>(s => s.AddSlot("Slot", true));
			var nodeAdd = AccessTools.DeclaredMethod(typeof(NodeUiBuilderPatches), nameof(AddNodeSlot));
			return ReplaceCallWithCaller(instructions, add, nodeAdd);
		}
	}

	private static Slot AddNodeSlot(Slot parent, string name, bool persistent, UIBuilder ui) {
		if (!IsNodeBuilder(ui)) return parent.AddSlot(name, persistent);
		var previous = nextWorld;
		try {
			nextWorld = parent.World;
			return parent.AddSlot(name, persistent);
		} finally {
			nextWorld = previous;
		}
	}

	// Consume before initialization can call user code. A slot created by a SlotAdded listener or
	// another component on the same thread takes the native path.
	private static bool Take(World world) {
		if (nextWorld == null || nextWorld != world) return false;
		nextWorld = null;
		return true;
	}

	// Share the eight slot subscriptions. The changed field identifies its owning slot.
	private static class Handlers {
		private static SyncFieldEvent<T> Share<T>(string method) {
			var handler = AccessTools.DeclaredMethod(typeof(Slot), method, [typeof(SyncField<T>)])
				.CreateDelegate<Action<Slot, SyncField<T>>>();
			return field => { if (field.Parent is Slot slot) handler(slot, field); };
		}

		private static ReferenceEvent<Slot> ShareParent() {
			var handler = AccessTools.DeclaredMethod(typeof(Slot), nameof(NewParentSlotAvailable), [typeof(SyncRef<Slot>)])
				.CreateDelegate<Action<Slot, SyncRef<Slot>>>();
			return field => { if (field.Parent is Slot slot) handler(slot, field); };
		}

		internal static readonly ReferenceEvent<Slot> NewParentSlotAvailable = ShareParent();
		internal static readonly SyncFieldEvent<bool> PersistentValueChanged = Share<bool>(nameof(PersistentValueChanged));
		internal static readonly SyncFieldEvent<bool> ActiveValueChanged = Share<bool>(nameof(ActiveValueChanged));
		internal static readonly SyncFieldEvent<float3> PositionChanged = Share<float3>(nameof(PositionChanged));
		internal static readonly SyncFieldEvent<floatQ> RotationChanged = Share<floatQ>(nameof(RotationChanged));
		internal static readonly SyncFieldEvent<float3> ScaleChanged = Share<float3>(nameof(ScaleChanged));
		internal static readonly SyncFieldEvent<long> OrderOffsetValueChanged = Share<long>(nameof(OrderOffsetValueChanged));
		internal static readonly SyncFieldEvent<string> NameValueChanged = Share<string>(nameof(NameValueChanged));
	}

	[HarmonyPatch(typeof(Slot), "Initialize", [typeof(World), typeof(bool)])]
	private static class SlotInitializePatch {
		private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator) {
			// If an engine update changes a callback, let the module skip this patch at startup.
			RuntimeHelpers.RunClassConstructor(typeof(Handlers).TypeHandle);
			var code = new List<CodeInstruction>(instructions);
			var useShared = generator.DeclareLocal(typeof(bool));
			yield return new CodeInstruction(OpCodes.Ldarg_1);
			yield return new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(NodeUiBuilderPatches), nameof(Take)));
			yield return new CodeInstruction(OpCodes.Stloc, useShared);
			for (int i = 0; i < code.Count; i++) {
				// Change only the delegate constructed at a native subscription. Keep the original event
				// add, handler ordering and all the slot's initialization and disposal code.
				if (i + 3 < code.Count && code[i].IsLdarg(0) && code[i + 1].opcode == OpCodes.Ldftn &&
					code[i + 1].operand is MethodInfo { DeclaringType: var owner } handler && owner == typeof(Slot) &&
					code[i + 2].opcode == OpCodes.Newobj && code[i + 2].operand is ConstructorInfo ctor &&
					code[i + 3].operand is MethodInfo { Name: "add_OnValueChange" or "add_OnTargetChange" } &&
					AccessTools.DeclaredField(typeof(Handlers), handler.Name) is { } shared && shared.FieldType == ctor.DeclaringType) {
					var bind = generator.DefineLabel();
					var subscribe = generator.DefineLabel();
					yield return new CodeInstruction(OpCodes.Ldloc, useShared).MoveLabelsFrom(code[i]);
					yield return new CodeInstruction(OpCodes.Brfalse, bind);
					yield return new CodeInstruction(OpCodes.Ldsfld, shared);
					yield return new CodeInstruction(OpCodes.Br, subscribe);
					code[i].labels.Add(bind);
					code[i + 3].labels.Add(subscribe);
				}
				yield return code[i];
			}
		}
	}

	// Text.OnAttach can use the builder's final font immediately on the text being attached.
	[ThreadStatic] private static Text attaching;
	[ThreadStatic] private static IAssetProvider<FontSet> font;

	[HarmonyPatch]
	private static class BuilderTextPatch {
		private static MethodBase TargetMethod() => AccessTools.DeclaredMethod(typeof(UIBuilder), nameof(UIBuilder.Text),
			[typeof(LocaleString).MakeByRefType(), typeof(bool), typeof(Alignment?), typeof(bool), typeof(string)]);

		private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) {
			var attach = SymbolExtensions.GetMethodInfo<Slot>(s => s.AttachComponent<Text>(true, null));
			var build = AccessTools.DeclaredMethod(typeof(NodeUiBuilderPatches), nameof(AttachNodeText));
			return ReplaceCallWithCaller(instructions, attach, build);
		}
	}

	private static Text AttachNodeText(Slot slot, bool onAttach, Action<Text> before, UIBuilder ui) {
		if (!onAttach || before != null || ui.Style.Font is not { } target || !IsNodeBuilder(ui))
			return slot.AttachComponent(onAttach, before);
		var previous = (attaching, font);
		try {
			font = target;
			return slot.AttachComponent<Text>(beforeAttach: static text => attaching = text);
		} finally {
			(attaching, font) = previous;
		}
	}

	[HarmonyPatch(typeof(Text), "OnAttach")]
	private static class TextOnAttachPatch {
		private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) {
			var getDefault = SymbolExtensions.GetMethodInfo<World>(w => w.GetDefaultFont());
			var choose = AccessTools.DeclaredMethod(typeof(NodeUiBuilderPatches), nameof(ChooseFont));
			return ReplaceCallWithCaller(instructions, getDefault, choose);
		}
	}

	private static IAssetProvider<FontSet> ChooseFont(World world, Text text) =>
		text == attaching ? font : world.GetDefaultFont();

	// Every rect attached during BuildUI joins the same dirty list before the first canvas update.
	[HarmonyPatch(typeof(ProtoFluxNodeVisual), "BuildUI")]
	private static class CanvasCapacityPatch {
		private static readonly AccessTools.FieldRef<Canvas, List<RectTransform>> Dirty =
			AccessTools.DeclaredField(typeof(Canvas), "_dataModelDirtyTransforms") is { } field && field.FieldType == typeof(List<RectTransform>)
				? AccessTools.FieldRefAccess<Canvas, List<RectTransform>>(field) : null;

		private static bool Prepare() => Dirty != null;

		private static void Prefix(UIBuilder ui) {
			if (Config.GetValue(ENABLED)) Dirty(ui.Canvas).EnsureCapacity(32);
		}
	}
}

// Worker initializes every sync member twice through generated switch getters. Read the stock fields
// directly, preserving the engine's initialization order and both phases.
internal static class NodeMemberInitialization {
	private sealed class WorldPlans(World world) : Dictionary<Type, Plan> {
		internal readonly World World = world;
	}

	private sealed class Plan(ushort[] order) {
		internal readonly ushort[] Order = order;
		internal volatile Action<Worker> Initialize;
		internal volatile Action<Worker> Finish;
	}

	private sealed class Layout {
		internal FieldInfo[] Fields;
		internal Plan Sequential;
		// Only the compiler accesses this delegate. EndInitPhase always runs in field order.
		internal Action<Worker> Finish;
	}

	private static readonly Dictionary<Type, Layout> Layouts = new() {
		[typeof(Slot)] = new(),
		[typeof(RectTransform)] = new(),
		[typeof(LayoutElement)] = new(),
		[typeof(Image)] = new(),
		[typeof(Text)] = new(),
		[typeof(VerticalLayout)] = new(),
		[typeof(OverlappingLayout)] = new(),
		[typeof(HorizontalLayout)] = new()
	};
	private static readonly TaskScheduler Compiler = new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default, 1).ExclusiveScheduler;
	private static readonly ConditionalWeakTable<World, WorldPlans> Worlds = new();
	[ThreadStatic] private static WorldPlans current;

	[HarmonyPatch(typeof(ProtoFluxNodeVisual), nameof(ProtoFluxNodeVisual.GenerateVisual))]
	private static class BuildPatch {
		private static void Prefix(ProtoFluxNodeVisual __instance, out (bool, WorldPlans) __state) {
			__state = (true, current);
			current = Config.GetValue(ENABLED) ? Worlds.GetValue(__instance.World, static w => new(w)) : null;
		}

		private static void Finalizer((bool entered, WorldPlans plans) __state) {
			if (__state.entered) current = __state.plans;
		}
	}

	private static readonly MethodInfo InitializeMember = AccessTools.Method(typeof(ISyncMember), nameof(ISyncMember.Initialize));
	private static readonly MethodInfo EndMember = AccessTools.Method(typeof(IInitializable), nameof(IInitializable.EndInitPhase));
	private static readonly MethodInfo GetWorld = AccessTools.PropertyGetter(typeof(Worker), nameof(Worker.World));
	private static readonly AccessTools.FieldRef<ReferenceController, Dictionary<RefID, List<IWorldElementReceiver>>> Waiting =
		AccessTools.DeclaredField(typeof(ReferenceController), "referencesToResolve") is { } field &&
		field.FieldType == typeof(Dictionary<RefID, List<IWorldElementReceiver>>)
			? AccessTools.FieldRefAccess<ReferenceController, Dictionary<RefID, List<IWorldElementReceiver>>>(field) : null;

	private static Plan Create(Worker worker) {
		var type = worker.GetType();
		if (!Layouts.TryGetValue(type, out var layout)) return null;
		lock (layout) {
			// WorkerInitializer gives each exact type one field layout across worlds. Validate
			// it against the engine getter on the first real instance, on its own world thread.
			layout.Fields ??= GetFields(worker) ?? [];
			if (layout.Fields.Length == 0 || layout.Fields.Length != worker.SyncMemberCount) return null;
			var order = worker.World.GetRandomizationTable(worker.SyncMemberCount);
			if (order == null && layout.Sequential != null) return layout.Sequential;

			var plan = new Plan(order == null ? null : (ushort[])order.Clone());
			// The compiler receives only type metadata and a snapshot of the permutation.
			// Native traversal handles any worker built before the delegates are ready.
			Task.Factory.StartNew(() => Compile(type, layout, plan), CancellationToken.None,
				TaskCreationOptions.DenyChildAttach, Compiler);
			if (order == null) layout.Sequential = plan;
			return plan;
		}
	}

	private static FieldInfo[] GetFields(Worker worker) {
		var fields = new FieldInfo[worker.SyncMemberCount];
		for (int i = 0; i < fields.Length; i++) {
			var field = worker.GetSyncMemberFieldInfo(i);
			if (field == null || !field.IsInitOnly || !typeof(ISyncMember).IsAssignableFrom(field.FieldType) ||
				field.GetValue(worker) is not ISyncMember member || !ReferenceEquals(member, worker.GetSyncMember(i))) return null;
			fields[i] = field;
		}
		return fields;
	}

	private static void Compile(Type type, Layout layout, Plan plan) {
		try {
			plan.Finish = layout.Finish ??= Emit(type, layout.Fields, null, false).CreateDelegate<Action<Worker>>();
			plan.Initialize = Emit(type, layout.Fields, plan.Order, true).CreateDelegate<Action<Worker>>();
		} catch (Exception e) {
			Logger.Error($"Could not prepare native member traversal for {type.Name}", e);
		}
	}

	private static DynamicMethod Emit(Type type, FieldInfo[] fields, ushort[] order, bool initializing) {
		var method = new DynamicMethod((initializing ? "Initialize_" : "EndInit_") + type.Name, typeof(void),
			[typeof(Worker)], typeof(NodeMemberInitialization), true);
		var il = method.GetILGenerator();
		var owner = il.DeclareLocal(type);
		il.Emit(OpCodes.Ldarg_0);
		il.Emit(OpCodes.Castclass, type);
		il.Emit(OpCodes.Stloc, owner);
		for (int i = 0; i < fields.Length; i++) {
			il.Emit(OpCodes.Ldloc, owner);
			il.Emit(OpCodes.Ldfld, fields[order == null ? i : order[i]]);
			if (initializing) {
				il.Emit(OpCodes.Ldloc, owner);
				il.Emit(OpCodes.Call, GetWorld);
				il.Emit(OpCodes.Ldloc, owner);
			}
			il.Emit(OpCodes.Callvirt, initializing ? InitializeMember : EndMember);
		}
		il.Emit(OpCodes.Ret);
		return method;
	}

	private static bool Initialize(Worker worker) {
		var plans = current;
		if (plans == null || worker.World != plans.World) return false;
		var type = worker.GetType();
		if (!plans.TryGetValue(type, out var plan)) {
			try { plan = Create(worker); }
			catch (Exception e) { Logger.Error($"Could not prepare native member traversal for {type.Name}", e); }
			plans[type] = plan;
		}
		var initialize = plan?.Initialize;
		if (initialize == null) return false;
		// RegisterReference can synchronously hand a new field to arbitrary receiver code.
		// Such a callback can edit the permutation between fields. Leave that traversal to Worker.
		if (Waiting == null || Waiting(worker.World.ReferenceController).Count != 0) return false;
		// GetRandomizationTable exposes the world's array. If its contents have been changed,
		// or randomization was enabled after the first build, use the native indexing loop.
		var order = worker.World.GetRandomizationTable(worker.SyncMemberCount);
		if (!order.AsSpan().SequenceEqual(plan.Order)) return false;
		initialize(worker);
		return true;
	}

	[HarmonyPatch(typeof(Worker), "InitializeWorker")]
	private static class InitializePatch {
		private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator) {
			var code = new List<CodeInstruction>(instructions);
			var count = AccessTools.PropertyGetter(typeof(Worker), nameof(Worker.SyncMemberCount));
			var defaults = AccessTools.DeclaredMethod(typeof(Worker), "InitializeSyncMemberDefaults");
			int start = code.FindIndex(i => i.Calls(count)) - 1;
			int end = code.FindIndex(i => i.Calls(defaults)) - 1;
			if (start < 0 || end <= start || !code[start].IsLdarg(0) || !code[end].IsLdarg(0) ||
				code.GetRange(start, end - start).FindAll(i => i.Calls(InitializeMember)).Count != 2)
				throw new InvalidOperationException("Unrecognized Worker sync member initialization loop");
			var done = generator.DefineLabel();
			code[end].labels.Add(done);
			CodeInstruction[] initialize = [
				new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[start]),
				new(OpCodes.Call, AccessTools.DeclaredMethod(typeof(NodeMemberInitialization), nameof(Initialize))),
				new(OpCodes.Brtrue, done)
			];
			code.InsertRange(start, initialize);
			return code;
		}
	}

	[HarmonyPatch(typeof(Worker), "EndInitializationStageForMembers")]
	private static class FinishPatch {
		private static bool Prefix(Worker __instance) {
			if (current == null || __instance.World != current.World ||
				!current.TryGetValue(__instance.GetType(), out var plan) || plan?.Finish is not { } finish) return true;
			finish(__instance);
			return false;
		}
	}
}

// Equal-distance canvases at the stock sorting order can draw a node's background over
// its own text and connectors. Leave room for secondary chunks such as the display timeline.
[HarmonyPatch(typeof(ProtoFluxNodeVisual))]
internal static class CanvasOrder {
	private const int Default = -32000;
	private const int Count = 4096;
	private const int Step = 4;
	private static readonly ConditionalWeakTable<World, Orders> Worlds = new();

	// Rotate each author's starting point. Stay below the engine's first dash layer (-15000).
	// Also account for an old save or a stock duplicate arriving with an already used order.
	private sealed class Orders(World world) {
		private readonly Dictionary<int, WeakReference<Canvas>> used = new();
		private int next = (world.LocalUser?.AllocationID ?? 0) * 2531;

		internal int Reserve(Canvas canvas, int preferred) {
			if (preferred != Default && Claim(canvas, preferred)) return preferred;
			for (int i = 0; i < Count; i++) {
				int order = Default + 1 + (next++ & (Count - 1)) * Step;
				if (Claim(canvas, order)) return order;
			}
			return preferred;
		}

		private bool Claim(Canvas canvas, int order) {
			if (!used.TryGetValue(order, out var owner)) used.Add(order, new(canvas));
			else if (!owner.TryGetTarget(out var existing) || existing.IsRemoved) owner.SetTarget(canvas);
			else return existing == canvas;
			return true;
		}
	}

	private static bool Managed(Canvas canvas) {
		int index = canvas.StartingOffset.Value - Default - 1;
		return (uint)index < Count * Step && index % Step == 0 && StyleTag.Has(canvas.Slot);
	}

	internal static void Publish(ProtoFluxNodeVisual visual) {
		if (visual.Slot.GetComponent<Canvas>() is { StartingOffset: { IsDriven: false, Value: Default } } canvas)
			canvas.StartingOffset.Value = Worlds.GetValue(canvas.World, static w => new(w)).Reserve(canvas, Default);
	}

	[HarmonyPostfix, HarmonyPatch("OnDuplicate")]
	private static void Copied(ProtoFluxNodeVisual __instance) {
		if (Config.GetValue(ENABLED) &&
			__instance.Slot.GetComponent<Canvas>() is { StartingOffset.IsDriven: false } canvas &&
			Managed(canvas) && Permissions.HasPermission(__instance))
			canvas.StartingOffset.Value = Worlds.GetValue(canvas.World, static w => new(w)).Reserve(canvas, Default);
	}

	// Only touch the local renderers UIX creates for an existing graph. UIX clears the event on disposal.
	[HarmonyPostfix, HarmonyPatch("OnStart")]
	private static void Started(ProtoFluxNodeVisual __instance) {
		if (__instance.Slot.GetComponent<Canvas>() is not { StartingOffset.IsDriven: false } canvas) return;
		int shared = canvas.StartingOffset.Value;
		if (shared != Default && !Managed(canvas)) return;
		int offset = Worlds.GetValue(canvas.World, static w => new(w)).Reserve(canvas, shared) - shared;
		if (offset == 0) return;
		Action<MeshRenderer> apply = renderer => {
			int order = renderer.SortingOrder.Value;
			if (order >= shared && order < shared + canvas.LastRendererCount && !renderer.SortingOrder.IsDriven)
				renderer.SortingOrder.Value = order + offset;
		};
		canvas.OnLocalSubmissionFinished += c => {
			if (c.StartingOffset.Value == shared && !c.StartingOffset.IsDriven && Config.GetValue(ENABLED))
				c.ComputeRootSlot?.ForeachComponentInChildren(apply, includeLocal: true);
		};
	}
}
