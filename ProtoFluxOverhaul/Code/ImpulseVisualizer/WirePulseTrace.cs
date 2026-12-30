using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;

using ProtoFlux.Core;
using ProtoFlux.Runtimes.Execution;
using ProtoFlux.Runtimes.Execution.Nodes.Actions;

using AsyncHandler = ProtoFlux.Runtimes.Execution.AsyncExecutionOperationHandler<FrooxEngine.ProtoFlux.FrooxEngineContext>;
using ChangesDispatcher = ProtoFlux.Runtimes.Execution.ExecutionChangesDispatcher<FrooxEngine.ProtoFlux.FrooxEngineContext>;
using EventDispatcher = ProtoFlux.Runtimes.Execution.ExecutionEventDispatcher<FrooxEngine.ProtoFlux.FrooxEngineContext>;
using FluxRuntime = ProtoFlux.Runtimes.Execution.ExecutionRuntime<FrooxEngine.ProtoFlux.FrooxEngineContext>;
using SlotEvents = FrooxEngine.ProtoFlux.Runtimes.Execution.Nodes.FrooxEngine.Slots;
using Step = (bool Last, ProtoFlux.Core.IOperation Stitched);
using SyncHandler = ProtoFlux.Runtimes.Execution.ExecutionOperationHandler<FrooxEngine.ProtoFlux.FrooxEngineContext>;
using UpdateDispatcher = ProtoFlux.Runtimes.Execution.ExecutionUpdateDispatcher<FrooxEngine.ProtoFlux.FrooxEngineContext>;

namespace ProtoFluxOverhaul {
	public sealed class ImpulseVisualizerModule : IPfoModule {
		public PfoFeatures Feature => PfoFeatures.ImpulseVisualizer;

		public void Initialize() {
			WirePulseTrace.Configure();
			// PatchAll, not the per-class patching the other modules use. The dispatcher copies and the calls redirected to
			// them only work together, so one broken patch has to fail Initialize and turn the whole module off.
			ModulePatches.Hooks.PatchAll(GetType().Assembly);
			FavoriteTemplates.OnChange(TemplateKind.Wire, WirePulseVisuals.RefreshIndicator);
		}

		public void ConfigurationChanged(Setting setting) {
			bool wasEnabled = WirePulseTrace.Enabled;
			WirePulseTrace.Configure();
			bool activated = WirePulseTrace.Enabled && !wasEnabled;
			bool clear = setting == WIRE_PULSE_SEQUENTIAL || ((setting == WIRE_PULSE_VISUALS || setting == ENABLED) && !WirePulseTrace.Enabled);
			bool indicator = setting == WIRE_PULSE_PROFILE_PICTURE;
			if (!activated && !clear && !indicator) return;
			LiveWorlds.ForEach(world => {
				if (indicator) WirePulseVisuals.RefreshIndicator(world);
				if (clear) WirePulseVisuals.Clear(world);
				if (activated) WirePulseVisuals.Refresh(world);
			});
		}
	}

	// Observes execution without changing its result, scheduling or exceptions.
	internal static class WirePulseTrace {
		internal static volatile bool Enabled;
		internal static volatile bool ReportNewConnections;
		internal static volatile bool Sequential;
		private static readonly AsyncLocal<INode> CurrentSource = new();
		internal static readonly AsyncLocal<WirePulseJourney> Journey = new();
		private static int observationFailed, instrumentationFailed;

		internal static void Configure() {
			var config = Config;
			Enabled = config != null && config.GetValue(ENABLED) && config.GetValue(WIRE_PULSE_VISUALS);
			ReportNewConnections = Enabled && config.GetValue(WIRE_PULSE_REPORTING);
			Sequential = config != null && config.GetValue(WIRE_PULSE_SEQUENTIAL);
		}

		internal static bool CanObserve(FrooxEngineContext context)
			=> Enabled && WirePulseVisuals.HasWires(context.World, context.Group);

		internal static WirePulseJourney NewJourney() => Sequential ? new WirePulseJourney() : null;

		// What a dispatch replaced, restored when it returns. A default scope was never entered and restores nothing.
		private readonly struct SourceScope(INode source, WirePulseJourney journey) : IDisposable {
			internal readonly bool Entered = true;
			internal readonly INode Source = source;
			internal readonly WirePulseJourney Journey = journey;
			public void Dispose() => RestoreSource(this);
		}

		private static SourceScope CaptureSource() => new(CurrentSource.Value, Journey.Value);

		private static void RestoreSource(SourceScope previous) {
			if (!previous.Entered) return;
			CurrentSource.Value = previous.Source;
			Journey.Value = previous.Journey;
		}

		// After a handler in the middle of a sequence the engine runs the next handler, no matter what the middle one
		// returned, provided the return was non-null. Stitched is the exact outgoing edge selected at build time.
		internal static SyncHandler Wrap(INode owner, SyncHandler handler, Step step) => context => {
			if (!CanObserve(context)) return handler(context);
			var previous = CurrentSource.Value;
			CurrentSource.Value = owner;
			try {
				var next = handler(context);
				if (next != null) Observe(owner, next, context, false, step);
				return next;
			} finally {
				CurrentSource.Value = previous;
			}
		};

		internal static AsyncHandler WrapAsync(INode owner, AsyncHandler handler, Step step)
			=> context => CanObserve(context) ? RunAsync(owner, handler, context, step) : handler(context);

		// Async methods restore the caller's AsyncLocal values when they return.
		private static async Task<IOperation> RunAsync(INode owner, AsyncHandler handler, FrooxEngineContext context, Step step) {
			CurrentSource.Value = owner;
			var next = await handler(context);
			if (next != null) Observe(owner, next, context, false, step);
			return next;
		}

		// A sequence returns its final target to the engine's loop, which then enters that target's sequence. The pending
		// return kept here stops that edge from being observed twice.
		private sealed class ReturnState {
			internal IOperation Target;
			internal WirePulseJourney Journey;

			internal void Set(IOperation target) {
				Target = target;
				Journey = target == null ? null : WirePulseTrace.Journey.Value;
			}
		}

		private static readonly ConditionalWeakTable<FrooxEngineContext, ReturnState> Returned = new();

		[HarmonyPatch(typeof(ProtoFluxController), nameof(ProtoFluxController.BorrowContext))]
		private static class ContextBorrowPatch {
			// If the engine aborts between sequences, the next sequence never runs and the pending return stays set. A pooled
			// context must not carry it into a new execution.
			private static void Postfix(FrooxEngineContext __result) {
				if (CanObserve(__result) && Returned.TryGetValue(__result, out var state)) state.Set(null);
			}
		}

		internal static IOperation RunSequence(WirePulseSequence sequence, FrooxEngineContext context) {
			if (!CanObserve(context)) return sequence.InvokeSync(context);
			var journey = Journey.Value;
			var state = EnterSequence(sequence.Operation, context);
			IOperation next = null;
			try {
				return next = sequence.InvokeSync(context);
			} finally {
				state.Set(next);
				Journey.Value = journey;
			}
		}

		internal static async Task<IOperation> RunTracedSequenceAsync(WirePulseSequence sequence, FrooxEngineContext context) {
			var state = EnterSequence(sequence.Operation, context);
			IOperation next = null;
			try {
				return next = await sequence.InvokeAsync(context);
			} finally {
				state.Set(next);
			}
		}

		// A sequence that the engine's loop enters because the previous one returned it continues the previous one's journey.
		private static ReturnState EnterSequence(IOperation operation, FrooxEngineContext context) {
			var state = Returned.GetOrCreateValue(context);
			bool returned = ReferenceEquals(state.Target, operation);
			Journey.Value ??= (returned ? state.Journey : null) ?? NewJourney();
			state.Set(null);
			if (!returned) Observe(CurrentSource.Value, operation, context, true, (true, null));
			return state;
		}

		private static void Observe(INode source, IOperation target, FrooxEngineContext context, bool entry, Step step) {
			try {
				if (!step.Last) target = step.Stitched;
				if (target == null || WirePulseIndex.Of(target) is not { } index) return;
				bool continuation = false;
				var journey = Sequential ? Journey.Value : null;
				// A dynamic trigger returns Next after dispatching its receivers. A sequence entered
				// inside that dispatch is a receiver call even when Next goes to the same operation.
				bool nestedTrigger = entry && source is DynamicImpulseTriggerBase or AsyncDynamicImpulseTriggerBase;
				if (!step.Last) {
					// The builder selected a continuation even if a separate Call points at this exact operation.
					continuation = true;
					if (source == null || !index.HasSingleContinuation(source, target)) return;
				} else if (nestedTrigger || source == null || !index.TryClassify(source, target, out continuation)) {
					if (!entry) return;
					// The current source may not have sent this impulse. A dynamic impulse trigger, for example, runs a
					// receiver on its own path. Use the target's only sender instead.
					var runner = source;
					source = index.Sender(target, out continuation, nestedTrigger ? runner : null);
					journey = journey?.ForReceiver(source, runner);
				}
				// A relay entered from the engine's loop runs the sequence the engine mapped it to. That can be an empty one
				// that ends at a later relay instead of at the chain's end.
				ObservePath(context.World, index, source, target, continuation, null, journey, followSequence: step.Last);
			} catch (Exception e) {
				Logger.ErrorOnce(ref observationFailed, "Wire pulse observation failed", e);
			}
		}

		// A vanilla display reports arrival. Walk back to the first provable sender, then
		// schedule the wires in execution order, stopping at that display.
		internal static void ObserveDisplay(World world, INode source, IOperation display, bool continuation, User executor) {
			if (WirePulseIndex.Of(display) is not { } index || !index.HasOnlySender(display, source)) return;
			var (start, target, kind) = index.DisplayStart(source, display, continuation);
			ObservePath(world, index, start, target, kind, display, NewJourney(), executor);
		}

		private static void ObservePath(World world, WirePulseIndex index, INode source, IOperation target, bool continuation,
			IOperation stop, WirePulseJourney journey, User executor = null, bool followSequence = false) {
			if (source != null) WirePulseVisuals.Enqueue(world, source, target, continuation, journey, executor);
			var relay = index.Path(target);
			if (followSequence) stop = relay?.Stop;
			WirePulseIndex.Relay cycleEntry = null;
			for (; relay != null && relay.Input != stop && relay != cycleEntry; relay = relay.Next) {
				if (relay.Visit < 0) cycleEntry ??= relay;
				WirePulseVisuals.Enqueue(world, relay.Input.OwnerNode, relay.Target, relay.Continuation, journey, executor);
			}
		}

		// Copy dispatchers for the FrooxEngine context only. A patch on the shared
		// generic method can break interface calls in other execution contexts.
		private const string NotCopied = "Dispatcher copy was not initialized.";
		private static readonly ConcurrentDictionary<Type, FieldInfo[]> ClosureFields = new();

		private static MethodInfo PrivateUpdateBucket => typeof(UpdateDispatcher)
			.GetMethod("UpdateBucket", BindingFlags.Instance | BindingFlags.NonPublic);
		private static MethodInfo RecursiveChanges => AccessTools.Method(typeof(ChangesDispatcher), "DispatchChangeToAllRecursively");

		[HarmonyPatch]
		private static class UpdateBucketCopy {
			private static MethodBase TargetMethod() => PrivateUpdateBucket;

			[HarmonyReversePatch, MethodImpl(MethodImplOptions.NoInlining)]
			internal static int Invoke(UpdateDispatcher instance, object list, ref NodeContextPath path, FrooxEngineContext context) {
				IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
					=> TrackDispatch(instructions, generator,
						AccessTools.Method(typeof(IExecutionUpdateReceiver<FrooxEngineContext>), nameof(IExecutionUpdateReceiver<FrooxEngineContext>.Update)));
				_ = Transpiler(null, null);
				throw new NotSupportedException(NotCopied);
			}
		}

		[HarmonyPatch]
		private static class DispatchCopies {
			[HarmonyPatch(typeof(UpdateDispatcher), nameof(UpdateDispatcher.UpdateAllBuckets))]
			[HarmonyReversePatch, MethodImpl(MethodImplOptions.NoInlining)]
			internal static int Updates(UpdateDispatcher instance, FluxRuntime runtime, FrooxEngineContext context) {
				IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
					=> instructions.MethodReplacer(PrivateUpdateBucket, AccessTools.DeclaredMethod(typeof(UpdateBucketCopy), nameof(UpdateBucketCopy.Invoke)));
				_ = Transpiler(null);
				throw new NotSupportedException(NotCopied);
			}

			[HarmonyPatch(typeof(ChangesDispatcher), nameof(ChangesDispatcher.DispatchChanges))]
			[HarmonyReversePatch, MethodImpl(MethodImplOptions.NoInlining)]
			internal static int Changes(ChangesDispatcher instance, FluxRuntime runtime, FrooxEngineContext context) {
				IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
					=> TrackDispatch(instructions, generator,
						AccessTools.Method(typeof(IExecutionChangeListener<FrooxEngineContext>), nameof(IExecutionChangeListener<FrooxEngineContext>.Changed)));
				_ = Transpiler(null, null);
				throw new NotSupportedException(NotCopied);
			}

			[HarmonyPatch(typeof(ChangesDispatcher), "DispatchChangeToAllRecursively")]
			[HarmonyReversePatch, MethodImpl(MethodImplOptions.NoInlining)]
			internal static int ChangesRecursively(ChangesDispatcher instance, FluxRuntime runtime, FrooxEngineContext context) {
				IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
					=> TrackDispatch(instructions.MethodReplacer(RecursiveChanges, AccessTools.DeclaredMethod(typeof(DispatchCopies), nameof(ChangesRecursively))), generator,
						AccessTools.Method(typeof(IExecutionChangeListener<FrooxEngineContext>), nameof(IExecutionChangeListener<FrooxEngineContext>.Changed)));
				_ = Transpiler(null, null);
				throw new NotSupportedException(NotCopied);
			}

			[HarmonyPatch(typeof(ChangesDispatcher), nameof(ChangesDispatcher.DispatchChangeToAllListeners))]
			[HarmonyReversePatch, MethodImpl(MethodImplOptions.NoInlining)]
			internal static int AllChanges(ChangesDispatcher instance, FluxRuntime runtime, FrooxEngineContext context) {
				IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
					=> instructions.MethodReplacer(RecursiveChanges, AccessTools.DeclaredMethod(typeof(DispatchCopies), nameof(ChangesRecursively)));
				_ = Transpiler(null);
				throw new NotSupportedException(NotCopied);
			}

			[HarmonyPatch(typeof(EventDispatcher), nameof(EventDispatcher.DispatchEvents))]
			[HarmonyReversePatch, MethodImpl(MethodImplOptions.NoInlining)]
			internal static void Events(EventDispatcher instance, FluxRuntime runtime, FrooxEngineContext context) {
				IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
					=> TrackDispatch(instructions, generator, AccessTools.Method(typeof(NodeEventHandler<FrooxEngineContext>), "Invoke"), eventData: true);
				_ = Transpiler(null, null);
				throw new NotSupportedException(NotCopied);
			}
		}

		// Untraced groups run the engine's dispatcher untouched.
		internal static int DispatchUpdates(UpdateDispatcher dispatcher, FluxRuntime runtime, FrooxEngineContext context) {
			if (!CanObserve(context)) return dispatcher.UpdateAllBuckets(runtime, context);
			using (CaptureSource()) return DispatchCopies.Updates(dispatcher, runtime, context);
		}

		internal static int DispatchChanges(ChangesDispatcher dispatcher, FluxRuntime runtime, FrooxEngineContext context) {
			if (!CanObserve(context)) return dispatcher.DispatchChanges(runtime, context);
			using (CaptureSource()) return DispatchCopies.Changes(dispatcher, runtime, context);
		}

		internal static int DispatchAllChanges(ChangesDispatcher dispatcher, FluxRuntime runtime, FrooxEngineContext context) {
			if (!CanObserve(context)) return dispatcher.DispatchChangeToAllListeners(runtime, context);
			using (CaptureSource()) return DispatchCopies.AllChanges(dispatcher, runtime, context);
		}

		internal static void DispatchEvents(EventDispatcher dispatcher, FluxRuntime runtime, FrooxEngineContext context) {
			if (CanObserve(context)) {
				using (CaptureSource()) DispatchCopies.Events(dispatcher, runtime, context);
			} else dispatcher.DispatchEvents(runtime, context);
		}

		[HarmonyPatch]
		private static class GroupDispatchPatch {
			private static MethodBase[] TargetMethods() => [
				AccessTools.Method(typeof(ProtoFluxNodeGroup), nameof(ProtoFluxNodeGroup.RunNodeUpdates)),
				AccessTools.Method(typeof(ProtoFluxNodeGroup), nameof(ProtoFluxNodeGroup.RunNodeChanges)),
				AccessTools.Method(typeof(ProtoFluxNodeGroup), nameof(ProtoFluxNodeGroup.RunNodeEvents))
			];

			private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) {
				var updates = typeof(UpdateDispatcher);
				var changes = typeof(ChangesDispatcher);
				var events = typeof(EventDispatcher);
				var trace = typeof(WirePulseTrace);
				instructions = instructions.MethodReplacer(AccessTools.Method(updates, nameof(UpdateDispatcher.UpdateAllBuckets)),
					AccessTools.Method(trace, nameof(DispatchUpdates)));
				instructions = instructions.MethodReplacer(AccessTools.Method(changes, nameof(ChangesDispatcher.DispatchChanges)),
					AccessTools.Method(trace, nameof(DispatchChanges)));
				instructions = instructions.MethodReplacer(AccessTools.Method(changes, nameof(ChangesDispatcher.DispatchChangeToAllListeners)),
					AccessTools.Method(trace, nameof(DispatchAllChanges)));
				return instructions.MethodReplacer(AccessTools.Method(events, nameof(EventDispatcher.DispatchEvents)),
					AccessTools.Method(trace, nameof(DispatchEvents)));
			}
		}

		// Harmony cannot patch .NET 11 runtime-async methods. Infer an async
		// receiver from a unique sender when no source scope was entered.
		[HarmonyPatch]
		private static class ImmediateDispatchPatch {
			private static IEnumerable<MethodBase> TargetMethods() => new[] {
				AccessTools.Method(typeof(ProtoFluxNodeGroup), nameof(ProtoFluxNodeGroup.ExecuteImmediatelly)),
				AccessTools.Method(typeof(ProtoFluxNodeGroup), nameof(ProtoFluxNodeGroup.ExecuteImmediatellyAsync))
			}.Where(method => !IsRuntimeAsync(method));

			private static void Prefix(ProtoFluxNodeGroup __instance, object __1, out SourceScope __state)
				=> __state = Enabled && WirePulseVisuals.HasWires(__instance.World, __instance) ? EnterSource(__1) : default;

			private static void Finalizer(SourceScope __state) => RestoreSource(__state);
		}

		// MethodImplAttributes.Async. Written as a number so the check also builds against older runtimes.
		private const MethodImplAttributes RuntimeAsync = (MethodImplAttributes)0x2000;

		private static bool IsRuntimeAsync(MethodBase method) => (method.MethodImplementationFlags & RuntimeAsync) != 0;

		// The engine's interface or delegate call stays as it is. EnterSource and RestoreSource are added around it.
		private static List<CodeInstruction> TrackDispatch(IEnumerable<CodeInstruction> instructions,
			ILGenerator generator, MethodInfo dispatch, bool eventData = false) {
			var context = generator.DeclareLocal(typeof(FrooxEngineContext));
			var data = eventData ? generator.DeclareLocal(typeof(object)) : null;
			var scope = generator.DeclareLocal(typeof(SourceScope));
			var result = new List<CodeInstruction>();
			foreach (var instruction in instructions) {
				if (!instruction.Calls(dispatch)) {
					result.Add(instruction);
					continue;
				}
				result.Add(new CodeInstruction(OpCodes.Stloc, eventData ? data : context).MoveLabelsFrom(instruction).MoveBlocksFrom(instruction));
				if (eventData) result.Add(new CodeInstruction(OpCodes.Stloc, context));
				result.Add(new CodeInstruction(OpCodes.Dup));
				result.Add(CodeInstruction.Call(typeof(WirePulseTrace), nameof(EnterSource)));
				result.Add(new CodeInstruction(OpCodes.Stloc, scope));
				result.Add(new CodeInstruction(OpCodes.Ldloc, context));
				if (eventData) result.Add(new CodeInstruction(OpCodes.Ldloc, data));
				result.Add(instruction);
				result.Add(new CodeInstruction(OpCodes.Ldloc, scope));
				result.Add(CodeInstruction.Call(typeof(WirePulseTrace), nameof(RestoreSource)));
			}
			return result;
		}

		// Most receivers are values and drives that send no impulse, so they run no sequence. Nothing is written for them,
		// because each write to an AsyncLocal allocates.
		private static SourceScope EnterSource(object receiver) {
			var source = FindSource(receiver, 0, out _);
			if (source is { FixedImpulseCount: 0, DynamicImpulseCount: 0 }) return default;
			var previous = CaptureSource();
			CurrentSource.Value = source;
			// A run nested in another execution, like a dynamic impulse receiver inside its trigger, continues the caller's
			// journey. Everything else starts its own.
			Journey.Value = previous.Journey?.ForReceiver(source, previous.Source) ?? NewJourney();
			return previous;
		}

		private static INode FindSource(object value, int depth, out bool ambiguous) {
			ambiguous = false;
			if (value is INode node) return node;
			if (value is ProtoFluxNode binding) return binding.NodeInstance;
			if (value == null || depth >= 4) return null;
			if (value is Delegate callback) return FindSource(callback.Target, depth + 1, out ambiguous);
			INode result = null;
			foreach (var field in ClosureFields.GetOrAdd(value.GetType(), ReferenceFields)) {
				var candidate = FindSource(field.GetValue(value), depth + 1, out ambiguous);
				if (ambiguous) return null;
				if (candidate == null) continue;
				if (result != null && !ReferenceEquals(result, candidate)) {
					ambiguous = true;
					return null;
				}
				result = candidate;
			}
			return result;
		}

		// Scheduled callbacks may carry their node in a compiler-generated closure. Only those closures are inspected, and
		// when one holds several different nodes none of them is picked.
		private static FieldInfo[] ReferenceFields(Type type) => type.IsDefined(typeof(CompilerGeneratedAttribute), false)
			? Array.FindAll(type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic), field => !field.FieldType.IsValueType)
			: [];

		private static FieldInfo operationSequences;
		private static AccessTools.FieldRef<ProtoFluxNodeGroup, FluxRuntime> groupRuntime;
		private static readonly ConcurrentDictionary<Type, PropertyInfo> HandlerLists = new();

		// Instrument on rebuild even when disabled so enabling pulses takes effect immediately.
		[HarmonyPatch(typeof(ProtoFluxNodeGroup), nameof(ProtoFluxNodeGroup.Rebuild))]
		private static class RebuildPatch {
			private static void Postfix(ProtoFluxNodeGroup __instance) {
				try {
					WirePulseVisuals.Invalidate(__instance.World);
					using var routes = PulseOwnership.Routes.Borrow();
					HashSet<INode> authored = null;
					bool firstBuild = Enabled && __instance.RebuildCount == 1;
					bool startup = false;
					foreach (var node in __instance.Nodes) {
						if (node.NodeInstance == null || !PulseOwnership.Authored(node, routes)) continue;
						(authored ??= new()).Add(node.NodeInstance);
						if (firstBuild && !startup)
							startup = node is SlotEvents.OnLoaded or SlotEvents.OnDuplicate or SlotEvents.OnStart
								or SlotEvents.OnActivated or SlotEvents.OnPaste or SlotEvents.OnPackageImported;
					}
					if (authored == null) return;
					groupRuntime ??= AccessTools.FieldRefAccess<ProtoFluxNodeGroup, FluxRuntime>("executionRuntime");
					Instrument(groupRuntime(__instance), authored);
					if (startup) WirePulseVisuals.PrepareLoaded(__instance, authored);
				} catch (Exception e) {
					Logger.ErrorOnce(ref instrumentationFailed, "Wire pulse handler instrumentation failed", e);
				}
			}
		}

		// Only this runtime's sequence objects are replaced. Patching the closed generic runtime methods globally breaks
		// interface dispatch for other context types.
		private static void Instrument(FluxRuntime runtime, HashSet<INode> authored) {
			WirePulseIndex.Invalidate(runtime);
			operationSequences ??= AccessTools.Field(typeof(FluxRuntime), "operationSequences");
			var sequences = (IDictionary)operationSequences.GetValue(runtime);
			// .NET Dictionary allows replacing existing values during enumeration. Aliases share handlers.
			var visited = new HashSet<object>(sequences.Count, ReferenceEqualityComparer.Instance);
			var entries = sequences.GetEnumerator();
			while (entries.MoveNext()) {
				var operation = (IOperation)entries.Key;
				var sequence = entries.Value;
				if (sequence is WirePulseSequence) continue;
				if (sequence != null && visited.Add(sequence)) WrapHandlers(sequence, authored);
				if (authored.Contains(operation.OwnerNode))
					sequences[operation] = WirePulseSequence.Wrap(sequence, operation);
			}
		}

		// BuildOperationStep keeps only the handler delegates. Recover the exact first-hop continuation for each
		// stitched step from the sequence's own origin. Different inputs on the same node can have different continuations.
		private static void WrapHandlers(object sequence, HashSet<INode> authored) {
			var handlers = (IList)HandlerLists.GetOrAdd(sequence.GetType(),
				static type => AccessTools.Property(type, "operationSequence")).GetValue(sequence);
			var operation = handlers.Count > 1 ? WirePulseSequence.GetOrigin(sequence) : null;
			HashSet<IOperation> skipped = null;
			for (int i = 0; i < handlers.Count; i++) {
				var handler = (Delegate)handlers[i];
				var owner = HandlerNode(handler);
				bool last = i == handlers.Count - 1;
				// Continuation relays have no handler. A call relay instead aliases a sequence with its own origin.
				skipped?.Clear();
				while (!last && operation != null && operation.OwnerNode != owner) {
					if (!(skipped ??= new()).Add(operation)) { operation = null; break; }
					operation = StitchedContinuation(operation);
				}
				var next = !last && operation?.OwnerNode == owner && owner != null ? StitchedContinuation(operation) : null;
				if (owner != null && authored.Contains(owner)) {
					var step = (last, next);
					handlers[i] = handler is SyncHandler sync
						? Wrap(owner, sync, step)
						: WrapAsync(owner, (AsyncHandler)handler, step);
				}
				operation = next;
			}
		}

		// Called only for an existing mid-sequence handler or a skipped relay. The engine already established that a
		// single connected continuation is supported. It tests dynamic continuations by their list name.
		private static IOperation StitchedContinuation(IOperation operation) {
			var node = operation.OwnerNode;
			if (node == null) return null;
			int input = operation.FindLinearOperationIndex();
			for (int i = 0; i < node.FixedImpulseCount; i++)
				if (node.GetImpulseType(i) == ImpulseType.Continuation && node.CanOperationContinueTo(input, node.GetImpulseName(i))
					&& node.GetImpulseTarget(i) is { } target) return target;
			for (int i = 0; i < node.DynamicImpulseCount; i++) {
				if (!node.CanOperationContinueTo(input, node.GetImpulseListName(i))) continue;
				var list = node.GetImpulseList(i);
				for (int j = 0; j < list.Count; j++)
					if (list.GetImpulseType(j) == ImpulseType.Continuation && list.GetImpulseTarget(j) is { } target) return target;
			}
			return null;
		}

		// Only empty aliases can end a relay path early. Resolve them while linking the path.
		internal static IOperation EmptyOrigin(IOperation input) =>
			input.OwnerNode.Runtime is FluxRuntime runtime &&
			operationSequences?.GetValue(runtime) is IDictionary sequences &&
			sequences[input] is WirePulseSequence { Original: { } original } && runtime.GetOperationSequenceSteps(input) == 0
				? WirePulseSequence.GetOrigin(original) : null;

		// Void and dynamic-input handlers sit behind engine wrapper objects.
		private static Node HandlerNode(Delegate handler) {
			for (int depth = 0; handler != null && depth < 4; depth++) {
				var target = handler.Target;
				if (target is Node node) return node;
				handler = target switch {
					VoidExecutionOperationWrapper<FrooxEngineContext> wrapper => wrapper.handler,
					AsyncVoidExecutionOperationWrapper<FrooxEngineContext> wrapper => wrapper.handler,
					// The dynamic-input wrappers are internal to the engine.
					_ when target?.GetType().Name is "ExecutionListOperationWrapper`1" or "AsyncExecutionListOperationWrapper`1"
						=> (Delegate)AccessTools.Property(target.GetType(), "Handler").GetValue(target),
					_ => null
				};
			}
			return null;
		}
	}

	// Branches share one arrival timeline. Only the world thread schedules it. The receiver and its trigger travel
	// together through the async execution context, so concurrent calls into the same receiver keep their own cause.
	internal sealed class WirePulseJourney(WirePulseJourney root, INode receiver, INode cause) {
		internal WirePulseJourney() : this(null, null, null) { }

		// The first arrival fits on the root. Only paths reaching a second node need a dictionary.
		private INode first;
		private double firstArrival;
		private Dictionary<INode, double> others;

		private bool TryArrival(INode node, out double arrival) {
			arrival = firstArrival;
			if (node == first) return true;
			arrival = 0;
			return others != null && others.TryGetValue(node, out arrival);
		}

		private void Arrive(INode node, double time) {
			if (first == null || first == node) {
				first = node;
				firstArrival = time;
			} else (others ??= new())[node] = time;
		}

		internal WirePulseJourney ForReceiver(INode node, INode trigger) =>
			node == null || trigger == null || ReferenceEquals(node, trigger) || (node == receiver && trigger == cause)
				? this : new(root ?? this, node, trigger);

		// Limit loops that outpace the visuals without truncating long acyclic paths.
		private const int Lead = 8;

		internal double Schedule(INode source, INode target, double now, float duration) {
			var timeline = root ?? this;
			if (!timeline.TryArrival(source, out double arrival) && source == receiver && cause != null)
				timeline.TryArrival(cause, out arrival);
			double start = Math.Max(now, arrival);
			if (start - now > duration * Lead && target != null && timeline.TryArrival(target, out _)) start = now;
			if (target != null) timeline.Arrive(target, start + duration);
			return start;
		}
	}

	// Node.GetImpulseTarget reflects over fields, so each built runtime's impulse wiring is read once into dictionaries.
	internal sealed class WirePulseIndex {
		private static readonly ConditionalWeakTable<NodeRuntime, WirePulseIndex> Runtimes = new();
		// Most inputs have one wire. Keep that edge inline and index individual outputs only at a fan-in.
		private readonly Dictionary<IOperation, (INode First, INode Second, bool Continuation)> senders = new();
		private Dictionary<(INode Source, IOperation Target), (int Count, int Continuations)> shared;

		internal sealed class Relay(IOperation input, IOperation target, bool continuation) {
			internal readonly IOperation Input = input, Target = target, Stop = WirePulseTrace.EmptyOrigin(input);
			internal readonly bool Continuation = continuation;
			internal Relay Next;
			internal int Visit;
		}

		private Dictionary<IOperation, Relay> relays;
		internal Relay Path(IOperation input) => relays?.GetValueOrDefault(input);

		internal static WirePulseIndex Of(IOperation target)
			=> target.OwnerNode?.Runtime is { } runtime ? Runtimes.GetValue(runtime, Build) : null;

		internal static void Invalidate(NodeRuntime runtime) => Runtimes.Remove(runtime);

		private static WirePulseIndex Build(NodeRuntime runtime) {
			var index = new WirePulseIndex();
			for (int i = 0; i < runtime.NodeCount; i++) index.Add(runtime.GetNodeGeneric(i));
			if (index.relays != null) index.LinkRelays();
			return index;
		}

		internal void Add(INode node) {
			IOperation connected = null;
			int connections = 0;
			bool continuation = false;
			// The flat dynamic accessors search the lists by reflection for every slot.
			// Walk each list directly, as OperationSequence.BuildOperationStep does.
			for (int i = 0, count = node.FixedImpulseCount; i < count; i++)
				if (node.GetImpulseTarget(i) is { } target) Connect(target, node.GetImpulseType(i));
			for (int i = 0, count = node.DynamicImpulseCount; i < count; i++) {
				var list = node.GetImpulseList(i);
				int size = list.Count, before = senders.Count;
				for (int j = 0; j < size; j++) {
					if (list.GetImpulseTarget(j) is { } target) Connect(target, list.GetImpulseType(j));
					// Grow once for a dense list. Sparse slots and repeated targets need little space.
					if (j == 15 && size > senders.Count && senders.Count - before >= 8)
						senders.EnsureCapacity(before + Math.Min(size, 2048));
				}
			}

			void Connect(IOperation target, ImpulseType type) {
				connected = target;
				continuation = type == ImpulseType.Continuation;
				connections++;
				ref var sender = ref CollectionsMarshal.GetValueRefOrAddDefault(senders, target, out bool exists);
				if (!exists) {
					sender = (node, null, continuation);
					return;
				}
				if (sender.Second == null) {
					(shared ??= new())[(sender.First, target)] = (1, sender.Continuation ? 1 : 0);
					sender.Second = node;
				} else sender.First = null; // Three wires stay ambiguous even when excluding a trigger.
				ref var edge = ref CollectionsMarshal.GetValueRefOrAddDefault(shared, (node, target), out _);
				edge.Count++;
				if (continuation) edge.Continuations++;
			}
			// The engine stitches passthrough operations out of its sequences, so their single outgoing edge is never executed
			// on its own.
			if (connections != 1 || node is not IExecutionNode execution) return;
			for (int i = 0; i < node.FixedOperationCount; i++)
				if (execution.IsOperationPassthrough(i) && node.GetOperation(i) is { } operation && operation != connected)
					(relays ??= new())[operation] = new Relay(operation, connected, continuation);
		}

		// The runtime call carries only the target, so several outputs of one node into the same operation can't be told apart.
		internal bool TryClassify(INode source, IOperation target, out bool continuation) {
			var edge = Edge(source, target);
			continuation = edge is { Count: 1, Continuations: 1 };
			return edge.Count == 1;
		}

		internal bool HasSingleContinuation(INode source, IOperation target) =>
			Edge(source, target).Continuations == 1;

		private (int Count, int Continuations) Edge(INode source, IOperation target) {
			if (!senders.TryGetValue(target, out var sender)) return default;
			if (sender.Second != null) return shared.GetValueOrDefault((source, target));
			return source == sender.First ? (1, sender.Continuation ? 1 : 0) : default;
		}

		internal INode Sender(IOperation target, out bool continuation, INode exclude = null) {
			var (first, second, kind) = senders.GetValueOrDefault(target);
			continuation = kind;
			if (first == null) return null;
			if (first != exclude) return second == null || second == exclude ? first : null;
			if (second == null || second == exclude) return null;
			continuation = shared[(second, target)].Continuations == 1;
			return second;
		}

		internal bool HasOnlySender(IOperation target, INode source) => source != null && Sender(target, out _) == source;

		// Only the world thread reads native displays. Cache the proven part of each relay path until rebuild.
		private Dictionary<IOperation, (INode, IOperation, bool)> displayStarts;

		internal (INode, IOperation, bool) DisplayStart(INode source, IOperation display, bool continuation) {
			if (relays == null) return (source, display, continuation);
			if (displayStarts != null && displayStarts.TryGetValue(display, out var start)) return start;
			var target = display;
			// A tick proves a path only through unambiguous single-input relays outside cycles.
			while (source.OperationCount == 1 && source.FixedOperationCount == 1 && source.GetOperation(0) is { } input &&
				Path(input) is { Visit: > 0 } relay && relay.Target == target && Sender(input, out bool incoming) is { } previous) {
				source = previous;
				target = input;
				continuation = incoming;
			}
			if (target != display) (displayStarts ??= new())[display] = (source, target, continuation);
			return (source, target, continuation);
		}

		// Each walk has a positive id. Revisiting that id identifies a cycle, marked -1.
		private void LinkRelays() {
			int walk = 0;
			foreach (var start in relays.Values) {
				if (start.Visit != 0) continue;
				walk++;
				var cursor = start;
				while (cursor is { Visit: 0 }) {
					cursor.Visit = walk;
					cursor.Next = Path(cursor.Target);
					cursor = cursor.Next;
				}
				while (cursor?.Visit == walk) {
					cursor.Visit = -1;
					cursor = cursor.Next;
				}
			}
		}
	}

	// The runtime sequence interface is internal. An emitted subclass implements it and forwards each step
	// here without reflection.
	public abstract class WirePulseSequence {
		private static readonly Type Contract = typeof(ExecutionRuntime<>).Assembly
			.GetType("ProtoFlux.Runtimes.Execution.IOperationSequence`1").MakeGenericType(typeof(FrooxEngineContext));
		private static readonly Lazy<Type> Emitted = new(Emit);
		private static readonly ConcurrentDictionary<Type, FieldInfo> Origins = new();

		internal IOperation Operation;
		public object Original { get; private set; }
		public abstract bool IsAsync { get; }

		// The emitted type forwards directly to the original. No per-sequence execution delegates.
		public abstract IOperation InvokeSync(FrooxEngineContext context);
		public abstract Task<IOperation> InvokeAsync(FrooxEngineContext context);
		public virtual IOperation ExecuteSync(FrooxEngineContext context) => WirePulseTrace.RunSequence(this, context);
		public virtual Task<IOperation> ExecuteAsync(FrooxEngineContext context) =>
			WirePulseTrace.CanObserve(context) ? WirePulseTrace.RunTracedSequenceAsync(this, context) : InvokeAsync(context);

		internal static WirePulseSequence Wrap(object original, IOperation operation) {
			var sequence = (WirePulseSequence)Activator.CreateInstance(Emitted.Value);
			sequence.Original = original;
			sequence.Operation = operation;
			return sequence;
		}

		internal static IOperation GetOrigin(object sequence) =>
			Origins.GetOrAdd(sequence.GetType(), static type => AccessTools.Field(type, "origin")).GetValue(sequence) as IOperation;

		// Inherited Execute methods implement the interface. Invoke methods call the engine's sequence.
		// A relay-only chain with no destination has no sequence, so its forwarded members return default.
		private static Type Emit() {
			var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("ProtoFluxOverhaul.WirePulseSequence"), AssemblyBuilderAccess.Run);
			assembly.SetCustomAttribute(new CustomAttributeBuilder(typeof(IgnoresAccessChecksToAttribute).GetConstructor([typeof(string)]),
				[Contract.Assembly.GetName().Name]));
			var type = assembly.DefineDynamicModule("Sequences").DefineType("WirePulseSequence", TypeAttributes.Public | TypeAttributes.Sealed,
				typeof(WirePulseSequence), [Contract]);
			type.DefineDefaultConstructor(MethodAttributes.Public);
			var original = typeof(WirePulseSequence).GetProperty(nameof(Original)).GetMethod;
			foreach (var method in Contract.GetMethods()) {
				var parameters = Array.ConvertAll(method.GetParameters(), static parameter => parameter.ParameterType);
				string name = method.Name switch {
					nameof(ExecuteSync) => nameof(InvokeSync),
					nameof(ExecuteAsync) => nameof(InvokeAsync),
					_ => method.Name
				};
				var body = type.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final,
					method.ReturnType, parameters);
				var il = body.GetILGenerator();
				var none = il.DefineLabel();
				il.Emit(OpCodes.Ldarg_0);
				il.Emit(OpCodes.Call, original);
				il.Emit(OpCodes.Dup);
				il.Emit(OpCodes.Brfalse, none);
				il.Emit(OpCodes.Castclass, Contract);
				for (short i = 1; i <= parameters.Length; i++) il.Emit(OpCodes.Ldarg, i);
				il.Emit(OpCodes.Callvirt, method);
				il.Emit(OpCodes.Ret);
				il.MarkLabel(none);
				il.Emit(OpCodes.Pop);
				if (method.ReturnType != typeof(void)) il.Emit(OpCodes.Ldloc, il.DeclareLocal(method.ReturnType));
				il.Emit(OpCodes.Ret);
			}
			return type.CreateType();
		}
	}
}

namespace System.Runtime.CompilerServices {
	// The runtime recognizes this attribute by name. An assembly that carries it may use the named assembly's internal
	// types. WirePulseSequence puts it on the assembly it emits.
	[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
	internal sealed class IgnoresAccessChecksToAttribute : Attribute {
		public IgnoresAccessChecksToAttribute(string assemblyName) => AssemblyName = assemblyName;

		public string AssemblyName { get; }
	}
}
