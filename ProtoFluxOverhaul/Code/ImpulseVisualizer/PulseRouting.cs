using System.Globalization;

using FrooxEngine.ProtoFlux.Runtimes.Execution.Nodes;
using FrooxEngine.ProtoFlux.Runtimes.Execution.Nodes.FrooxEngine.Time;
using FrooxEngine.UIX;

using ProtoFlux.Core;

using StampWriter = FrooxEngine.ProtoFlux.Runtimes.Execution.Nodes.WriteValueToGlobal<FrooxEngine.ProtoFlux.FrooxEngineContext, double>;

namespace ProtoFluxOverhaul;

using Flow = (ProtoFluxNode Node, ISyncRef Start, ISyncRef End, ISyncRef Count, ISyncRef Reverse, ISyncRef Iteration);
using Segment = (ProtoFluxImpulseProxy Proxy, INodeOperation Target, Slot Receipt);

// Tool markers last one session. Saved UI tags also identify authored nodes after load, paste or
// duplication.
internal static class PulseOwnership {
	private const string NodePrefix = "ProtoFluxOverhaul.PulseNode/";
	private const string EdgePrefix = "ProtoFluxOverhaul.PulseEdge/";
	private sealed class Mark(ValueField<string> field) {
		internal readonly ValueField<string> Field = field;
		private readonly string signature = field.Value.Value;

		internal bool Matches(ProtoFluxNode node) => !Field.IsRemoved && !Field.Persistent &&
			Field.Slot == node.Slot && Field.Value.Value == signature;
	}
	private static readonly ConditionalWeakTable<ProtoFluxNode, Mark> Marks = new();
	private static readonly ConditionalWeakTable<ProtoFluxWireManager, Edge> Bound = new();
	private static readonly ConditionalWeakTable<Slot, StrongBox<int>> Watched = new();

	private static string Signature(ProtoFluxNode owner, ValueField<string> field) => $"{NodePrefix}{owner.ReferenceID}/{field.ReferenceID}";

	internal static void MarkCreated(ProtoFluxNode owner) {
		var field = owner.Slot.AttachComponent<ValueField<string>>();
		field.Persistent = false;
		field.Value.Value = Signature(owner, field);
		Marks.AddOrUpdate(owner, new(field));
	}

	// Registration is not permission to publish. A relay may have its wire
	// before the tail is connected. Setup will not run on the earlier wires again.
	internal static bool Candidate(ProtoFluxNode node) => node is { IsRemoved: false } && (IsRelay(node) || Own(node));

	internal static bool Authored(ProtoFluxNode node, Routes routes = null) =>
		node is { IsRemoved: false } && (Own(node) || RelayEnd(node, routes) != null);

	private static bool Own(ProtoFluxNode node) {
		if (Marked(node)) return true;
		// Match GetVisual without a capturing predicate on every lookup.
		if (node.GetVisualSlot() is not { } slot || !StyleTag.Has(slot)) return false;
		foreach (var component in slot.Components)
			if (component is ProtoFluxNodeVisual { IsRemoved: false } visual && visual.Node.Target == node) return true;
		return false;
	}

	private static bool IsRelay(ProtoFluxNode node) => node is ContinuationRelay or CallRelay or AsyncCallRelay;

	// Keep the answers for one synchronous pass only. A reconnection, including
	// a cut halfway down a chain, must be visible on the very next pass.
	internal sealed class Routes : IDisposable {
		[ThreadStatic] private static Routes spare;
		private readonly Dictionary<ProtoFluxNode, ProtoFluxNode> ends = new();
		private readonly List<ProtoFluxNode> path = new();

		internal static Routes Borrow() {
			var routes = spare;
			spare = null;
			return routes ?? new();
		}

		public void Dispose() {
			path.Clear();
			ends.Clear();
			spare = this;
		}

		internal ProtoFluxNode Resolve(ProtoFluxNode node) {
			path.Clear();
			ProtoFluxNode end = null;
			while (IsRelay(node)) {
				// A repeated, unresolved entry is a cycle. It has no valid endpoint.
				if (!ends.TryAdd(node, null)) {
					end = ends[node];
					break;
				}
				path.Add(node);
				if (node.GetImpulse(0) is not { IsDriven: false } impulse ||
					OwningNode(impulse.Target) is not { IsRemoved: false } next || next == node) return null;
				if (Own(next)) {
					end = next;
					break;
				}
				node = next;
			}
			if (end != null) foreach (var hop in path) ends[hop] = end;
			return end;
		}
	}

	private static ProtoFluxNode RelayEnd(ProtoFluxNode node, Routes routes) {
		if (!IsRelay(node)) return null;
		if (routes != null) return routes.Resolve(node);
		using var single = Routes.Borrow();
		return single.Resolve(node);
	}

	private static bool Marked(ProtoFluxNode owner) {
		if (Marks.TryGetValue(owner, out var mark) && mark.Matches(owner)) return true;
		foreach (var component in owner.Slot.Components) {
			if (component is not ValueField<string> field || !Matches(field, owner)) continue;
			Marks.AddOrUpdate(owner, new(field));
			return true;
		}
		return false;
	}

	private static bool Matches(ValueField<string> field, ProtoFluxNode owner) =>
		!field.Persistent && field.Value.Value?.StartsWith(NodePrefix, StringComparison.Ordinal) == true && field.Value.Value == Signature(owner, field);

	internal static void WatchReceipts(ProtoFluxNode node) {
		if (Watched.TryGetValue(node.Slot, out _)) return;
		Watched.Add(node.Slot, new());
		node.Slot.ChildAdded += Changed;
		node.Slot.ChildRemoved += Changed;
		static void Changed(Slot parent, Slot child) {
			// A newly replicated child can arrive before its name and tag. Re-read after the batch.
			parent.World.RunSynchronously(() => {
				if (parent.IsRemoved) return;
				if (Watched.TryGetValue(parent, out var version)) version.Value++;
				WirePulseVisuals.Invalidate(parent.World);
			});
		}
	}

	[HarmonyPatch(typeof(ProtoFluxTool), "GenerateSlotNode")]
	private static class NewNodePatch {
		private static void Postfix(Type type, Slot __result) {
			if (!WirePulseTrace.Enabled || !ModuleHost.Has(PfoFeatures.Nodes | PfoFeatures.Wires) || __result == null) return;
			__result.ComponentAdded += Attached;
			void Attached(Component component) {
				if (component is not ProtoFluxNode node || node.GetType() != type) return;
				__result.ComponentAdded -= Attached;
				// Slot tags propagate to freshly generated UI and connectors. Keep author identity
				// on the node slot without changing the engine's inherited styling tags.
				if (node.NodeImpulseCount + node.NodeImpulseListCount + node.NodeOperationCount + node.NodeOperationListCount != 0)
					MarkCreated(node);
			}
		}
	}

	// Splitting a wire bypasses both GenerateSlotNode and TryConnectImpulse. The engine has
	// already assigned both targets here, but the tool hasn't called EnsureVisual yet.
	[HarmonyPatch(typeof(ProtoFluxImpulseProxy), nameof(ProtoFluxImpulseProxy.InsertRelay))]
	private static class InsertRelayPatch {
		private static void Postfix(ProtoFluxImpulseProxy __instance, ProtoFluxNode __result) {
			if (!WirePulseTrace.Enabled || __result == null) return;
			try {
				var source = __instance.Node.Target;
				var input = __instance.NodeImpulse.Target;
				var output = __result.GetImpulse(0);
				if (input?.Target != __result || input.IsDriven || output?.Target is not INodeOperation target ||
					OwningNode(input) != source || !Styled(__instance.Slot.GetComponentInParents<ProtoFluxNodeVisual>()) ||
					!Styled(OwningNode(target)?.GetVisual())) return;
				MarkCreated(__result);
				WirePulseVisuals.Invalidate(__result.World);
			} catch (Exception e) {
				Logger.Error("Failed to register an inserted impulse relay", e);
			}
		}
	}

	internal static ProtoFluxNode OwningNode(IWorldElement field) => field switch {
		ProtoFluxNode node => node,
		{ Parent: ProtoFluxNode parent } => parent,
		{ Parent: ISyncList { Parent: ProtoFluxNode parent } } => parent,
		_ => null
	};

	// Duplication runs on arbitrary content. A matching prefix alone is not a session record.
	internal static bool IsRecord(Slot slot) => !slot.PersistentSelf && slot.Name?.StartsWith(EdgePrefix, StringComparison.Ordinal) == true &&
		slot.Tag?.StartsWith($"{EdgePrefix}{slot.ReferenceID}/", StringComparison.Ordinal) == true;

	internal static bool IsRecord(Component component) {
		if (component is ValueField<string> { Persistent: false } field)
			foreach (var sibling in field.Slot.Components)
				if (sibling is ProtoFluxNode node && Matches(field, node)) return true;
		return false;
	}

	private static string EdgeName(ISyncRef impulse) => EdgePrefix + impulse.ReferenceID;
	private static string EdgeTag(Slot receipt, INodeOperation operation) => $"{EdgePrefix}{receipt.ReferenceID}/{operation.ReferenceID}";

	// A reference change can run inside DecodeDelta. Destroying a receipt there dirties
	// the shared slot list before the next network record can be read.
	internal static void Retire(IDestroyable item) {
		if (item is { IsRemoved: false })
			item.World.RunSynchronously(() => { if (!item.IsRemoved) item.Destroy(); }, immediatellyIfPossible: true);
	}

	internal static Slot Record(ProtoFluxNode node, ISyncRef impulse, INodeOperation operation) {
		var receipt = node.Slot.AddSlot(EdgeName(impulse), persistent: false);
		receipt.Tag = EdgeTag(receipt, operation);
		if (node.World.Session != null) receipt.DestroyWhenUserLeaves(node.LocalUser);
		void Reconnected(IChangeable _) {
			if (impulse.Value != operation.ReferenceID) Retire(receipt);
		}
		impulse.Changed += Reconnected;
		receipt.OnPrepareDestroy += _ => impulse.Changed -= Reconnected;
		return receipt;
	}

	// Saved UI already carries the style tag. A second session marker on the visual adds no information.
	// Older, unstyled relays qualify only while they feed an authored endpoint.
	internal static bool Styled(ProtoFluxNodeVisual visual, Routes routes = null) =>
		visual is { IsRemoved: false } && visual.Node.Target is { IsRemoved: false } node && visual.Slot.Parent == node.Slot &&
		(StyleTag.Has(visual.Slot) ? node.GetVisualSlot() == visual.Slot || Authored(node, routes) : RelayEnd(node, routes) != null);

	[HarmonyPatch(typeof(ProtoFluxNode), nameof(ProtoFluxNode.TryConnectImpulse))]
	private static class ConnectPatch {
		private static bool Prefix(ProtoFluxNode __instance, ISyncRef impulse, INodeOperation operation,
			ref bool __result, out IWorldElement __state) {
			__state = impulse?.Target;
			if (!WirePulseTrace.ReportNewConnections || !StockPulseReports.AlreadyConnected(__instance, impulse, operation)) return true;
			__result = true;
			return false;
		}

		private static void Postfix(ProtoFluxNode __instance, ISyncRef impulse, INodeOperation operation, IWorldElement __state, bool __result) {
			if (!__result || !WirePulseTrace.Enabled || operation == null || operation == __state || impulse?.Target != operation
				|| impulse.IsDriven || OwningNode(impulse) != __instance || !Styled(__instance.GetVisual()) || !Styled(OwningNode(operation)?.GetVisual())) return;
			try {
				if (WirePulseTrace.ReportNewConnections && StockPulseReports.TryCreate(__instance, impulse, operation)) return;
				if (impulse.Target != operation) return;
				Record(__instance, impulse, operation);
				WirePulseVisuals.Invalidate(__instance.World);
			} catch (Exception e) {
				Logger.Error("Failed to record an authored impulse connection", e);
			}
		}
	}

	// A relay without a marker follows its destination. On saved graphs prefer
	// the active styler. If none remains, peers agree on the lowest receipt ID.
	private static bool Recorder(ProtoFluxNode node, Routes routes) {
		if (node.World.Session == null) return true;
		bool marked = Marked(node);
		if (!marked && RelayEnd(node, routes) is { } end) {
			node = end;
			marked = Marked(node);
		}
		var maker = marked && Marks.TryGetValue(node, out var mark) ? node.World.GetUserByAllocationID(mark.Field.ReferenceID.User)
			: node.GetVisual() is { } visual ? Modded(StyleTag.Owner(visual.Slot)) ?? Modded(visual.Slot.GetAllocatingUser()) : null;
		return maker == null || maker.IsRemoved || maker.IsLocalUser;
	}

	// Only a user whose client runs the mod can record. The tag can name someone who has since dropped the mod, and a bare
	// tag names nobody. Then it's the user who loaded or pasted the UI, if their client runs the mod.
	private static User Modded(User user) => SharedAssets.HasUserSlot(user) ? user : null;

	private sealed class Edge(ProtoFluxImpulseProxy output, ProtoFluxOperationProxy input, ISyncRef impulse,
		INodeOperation operation, ProtoFluxNodeVisual from, ProtoFluxNodeVisual to, Slot receipt, string tag, StrongBox<int> version) {
		private readonly int generation = version.Value;
		private readonly string name = receipt.Name;
		internal Slot Receipt => receipt;
		internal bool Current(ProtoFluxWireManager wire, Routes routes) =>
			version.Value == generation && !receipt.IsRemoved && receipt.Name == name && receipt.Tag == tag && !receipt.PersistentSelf &&
			!output.IsRemoved && !input.IsRemoved &&
			output.Wire.Target == wire && output.ConnectPoint.Target == wire.Slot && wire.Slot.Parent == output.Slot &&
			input.ConnectPoint.Target == wire.ConnectPoint.Target && input.ConnectPoint.Target?.Parent == input.Slot &&
			output.NodeImpulse.Target == impulse && impulse.Target == operation && !impulse.IsDriven && input.NodeOperation.Target == operation &&
			Styled(from, routes) && Styled(to, routes) && output.Node.Target == from.Node.Target && input.Node.Target == to.Node.Target &&
			receipt.Parent == from.Node.Target.Slot &&
			output.Slot.IsChildOf(from.Slot) && input.Slot.IsChildOf(to.Slot);
	}

	internal static Slot Receipt(ProtoFluxWireManager wire) => FindReceipt(wire, null);

	internal static Slot FindReceipt(ProtoFluxWireManager wire, Routes routes) => ResolveReceipt(wire, routes, false, out _);

	// Only a world-thread refresh may adopt a missing receipt. Undo, paste,
	// and connections made by vanilla peers all bypass the tool's connect patch.
	internal static Slot ResolveReceipt(ProtoFluxWireManager wire, Routes routes, bool adopt, out bool created) {
		created = false;
		if (wire == null || wire.IsRemoved || wire.Slot is not { IsRemoved: false }) return null;
		if (Bound.TryGetValue(wire, out var edge)) {
			if (edge.Current(wire, routes)) return edge.Receipt;
			Bound.Remove(wire);
		}
		var output = wire.Slot.Parent?.GetComponent<ProtoFluxImpulseProxy>();
		var input = wire.ConnectPoint.Target?.Parent?.GetComponent<ProtoFluxOperationProxy>();
		if (output?.NodeImpulse.Target is not { IsDriven: false, Target: INodeOperation operation } impulse ||
			input?.NodeOperation.Target != operation || output.Wire.Target != wire || output.ConnectPoint.Target != wire.Slot ||
			input.ConnectPoint.Target != wire.ConnectPoint.Target || output.Node.Target is not { } sender || input.Node.Target is not { } receiver ||
			OwningNode(impulse) != sender || OwningNode(operation) != receiver) return null;
		var from = output.Slot.GetComponentInParents<ProtoFluxNodeVisual>();
		var to = input.Slot.GetComponentInParents<ProtoFluxNodeVisual>();
		if (output.IsRemoved || input.IsRemoved || from?.Node.Target != sender || to?.Node.Target != receiver ||
			!output.Slot.IsChildOf(from.Slot) || !input.Slot.IsChildOf(to.Slot) || !Styled(from, routes) || !Styled(to, routes)) return null;
		WatchReceipts(sender);
		string name = null;
		Slot first = null;
		string signature = null;
		for (int i = 0; i < sender.Slot.ChildrenCount; i++) {
			var receipt = sender.Slot[i];
			if (receipt.PersistentSelf || receipt.Name != (name ??= EdgeName(impulse))) continue;
			var tag = EdgeTag(receipt, operation);
			if (receipt.Tag != tag || (first != null && first.ReferenceID.CompareTo(receipt.ReferenceID) <= 0)) continue;
			first = receipt;
			signature = tag;
		}
		if (first == null) {
			if (!adopt || !WirePulseTrace.Enabled || !Recorder(sender, routes)) return null;
			// A report's LoopStart records the timestamp. Only the entry and LoopEnd carry the user's impulse.
			if (receiver is StampWriter && StockPulseReports.IsTimestamp(sender, impulse)) return null;
			first = Record(sender, impulse, operation);
			signature = first.Tag;
			created = true;
		}
		edge = new Edge(output, input, impulse, operation, from, to, first, signature, Watched.GetOrCreateValue(sender.Slot));
		if (created && !edge.Current(wire, routes)) {
			Retire(first);
			return null;
		}
		Bound.AddOrUpdate(wire, edge);
		return first;
	}
}

// An unwired For runs LoopStart once and returns LoopEnd as a continuation. A Sequence would change
// validation of continuation exports and async paths.
internal static class StockPulseReports {
	private static readonly ConditionalWeakTable<ISyncRef, Route> Routes = new();
	private static int reportedFailure;

	private static Flow Forwarder(Slot slot, bool asyncTarget) {
		if (asyncTarget) {
			var node = slot.AttachComponent<AsyncFor>();
			return (node, node.LoopStart, node.LoopEnd, node.Count, node.Reverse, node.LoopIteration);
		} else {
			var node = slot.AttachComponent<For>();
			return (node, node.LoopStart, node.LoopEnd, node.Count, node.Reverse, node.LoopIteration);
		}
	}

	private const string ReportName = "Pulse report";

	internal static bool IsTimestamp(ProtoFluxNode node, ISyncRef impulse) =>
		node.Slot.Name == ReportName && ReportStart(node) == impulse;

	private static ISyncRef ReportStart(ProtoFluxNode node) {
		ISyncRef start = node switch {
			For sync => sync.LoopStart,
			AsyncFor asynchronous => asynchronous.LoopStart,
			_ => null
		};
		return start?.Target is StampWriter writer && writer.Value.Target is WorldTimeDouble &&
			writer.Global.Target is GlobalValue<double> field && field.Slot == writer.Slot ? start : null;
	}

	internal static bool AlreadyConnected(ProtoFluxNode sender, ISyncRef impulse, INodeOperation operation) =>
		impulse != null && Routes.TryGetValue(impulse, out var route) &&
		route.Matches(sender, impulse, operation);

	internal static bool TryCreate(ProtoFluxNode sender, ISyncRef impulse, INodeOperation target) {
		var receiver = PulseOwnership.OwningNode(target);
		if (ReportStart(sender) != null || ReportStart(receiver) != null || sender.IsLocalElement != receiver.IsLocalElement ||
			target is not (ISyncNodeOperation or IAsyncNodeOperation)) return false;
		var type = NodeMetadataHelper.GetMetadata(sender.NodeType);
		ImpulseType? kind = null;
		for (int i = 0; i < sender.NodeImpulseCount; i++)
			if (sender.GetImpulse(i) == impulse) kind = type.FixedImpulses[i].Type;
		if (impulse.Parent is ISyncList list)
			for (int i = 0; i < sender.NodeImpulseListCount; i++)
				if (sender.GetImpulseList(i) == list) kind = type.DynamicImpulses[i].Type;
		if (kind is not (ImpulseType.Call or ImpulseType.AsyncCall or ImpulseType.Continuation) ||
			kind == ImpulseType.Call && target is IAsyncNodeOperation) return false;

		// Native Pack reparents each group node independently. Each binding gets its own slot,
		// under a root that will be included when the two authored endpoints are saved together.
		var root = sender.Slot.FindCommonRoot(receiver.Slot);
		if (root.IsLocalElement != sender.IsLocalElement || !root.IsActive) return false;
		var center = (sender.Slot.GlobalPosition + receiver.Slot.GlobalPosition) * 0.5f;
		Slot Place(string name, float y) {
			var slot = root.AddSlot(name);
			slot.GlobalRotation = sender.Slot.GlobalRotation;
			slot.GlobalScale = sender.Slot.GlobalScale;
			slot.GlobalPosition = center + sender.Slot.LocalVectorToGlobal(new float3(0, y, 0));
			return slot;
		}
		Slot forwarding = null, writing = null, timing = null, entry = null, exit = null;
		Flow flow = default;
		try {
			forwarding = Place(ReportName, 0);
			writing = Place("Pulse timestamp", 0.22f);
			timing = Place("Pulse world time", 0.42f);
			flow = Forwarder(forwarding, target is IAsyncNodeOperation);
			// A stock copy of the timestamp writer remaps its global to the copy on the same slot.
			var stamp = writing.AttachComponent<GlobalValue<double>>();
			stamp.Value.Value = -1d;
			var writer = writing.AttachComponent<StampWriter>();
			var clock = timing.AttachComponent<WorldTimeDouble>();
			writer.Global.Target = stamp;
			writer.Value.Target = clock;
			flow.Start.Target = writer.GetOperation(0);
			flow.End.Target = target;
			PulseOwnership.MarkCreated(flow.Node);
			if (!PulseOwnership.Styled(flow.Node.EnsureVisual()))
				throw new InvalidOperationException("The stock pulse forwarder has no authored visual.");
			// Publish the original source's new target last. An unavailable writer can never cut
			// the continuation, even on a stock peer, when packed, or after the author leaves.
			if (impulse.Target != target || impulse.IsDriven || !impulse.TrySet(flow.Node.GetOperation(0)))
				throw new InvalidOperationException("The impulse could not connect to its stock pulse forwarder.");
			entry = PulseOwnership.Record(sender, impulse, flow.Node.GetOperation(0));
			exit = PulseOwnership.Record(flow.Node, flow.End, target);
			new Route(sender, impulse, target, flow, writer, clock, stamp, entry, exit).Register();
			WirePulseVisuals.Invalidate(sender.World);
			return true;
		} catch (Exception error) {
			if (flow.Node != null && impulse.Target == flow.Node.GetOperation(0) && !impulse.TrySet(target)) {
				// The still-connected stock path owns the original destination. Keep it intact.
				Logger.Error("Could not restore a pulse connection after report setup failed", error);
				return true;
			}
			entry?.Destroy();
			exit?.Destroy();
			forwarding?.Destroy();
			writing?.Destroy();
			timing?.Destroy();
			Logger.Error("Using native pulse observation after stock report setup failed", error);
			return false;
		}
	}

	private sealed class Route(ProtoFluxNode sender, ISyncRef impulse, INodeOperation destination, Flow flow,
		StampWriter writer, WorldTimeDouble clock, GlobalValue<double> stamp, Slot entry, Slot exit) {
		private Observer observer;
		private double previous = stamp.Value.Value;
		private bool firstBind = true, pending, ended;
		// Whoever wrote the timestamp ran the impulse.
		private User pendingExecutor;

		internal bool Matches(ProtoFluxNode node, ISyncRef output, INodeOperation target) =>
			!ended && node == sender && impulse == output && destination == target && Connected();

		internal void Register() {
			Routes.Add(impulse, this);
			Routes.Add(flow.End, this);
			sender.Destroyed += End;
			flow.Node.Destroyed += End;
			foreach (var member in Members) member.Changed += Changed;
			stamp.Value.OnValueChange += Timestamp;
		}

		private void Timestamp(SyncField<double> field) {
			// Different executors' synchronized clocks can still differ by several network ticks.
			// The receipt owns this fresh field, so equality with its last value is the only replay test.
			double time = field.Value;
			if (!double.IsFinite(time) || time < 0 || time == previous) return;
			previous = time;
			if (!WirePulseTrace.Enabled || sender.World.Session == null) return;
			// Only the authority knows who sent an inbound delta. A local write fires this callback
			// before encoding, while LastModifyingUser can still be the previous writer.
			var executor = !field.IsLoading ? field.World.LocalUser : field.World.IsAuthority ? field.LastModifyingUser : null;
			if (firstBind) {
				pending = true;
				pendingExecutor = executor;
			} else {
				// This callback can run inside stock Write Global. Observation must never throw
				// through that call and interrupt the author's original continuation.
				try { observer?.Publish(executor); } catch (Exception error) {
					Logger.ErrorOnce(ref reportedFailure, "Failed to publish a stock pulse report", error);
				}
			}
		}

		// Inserting or removing a continuation relay replaces physical receipts, not the
		// timestamp writer. Only keep the report while it joins the same logical endpoints.
		private ISyncMember[] Members { get; } = [impulse, flow.Count, flow.Reverse, flow.Start, flow.End, flow.Iteration,
			writer.Global, writer.Value, writer.OnWritten, writer.OnFail];
		private void Changed(IChangeable member) {
			if ((member == impulse || member == flow.End) && ((ISyncRef)member).Value != RefID.Null) {
				observer?.Dispose();
				observer = null;
				firstBind = pending = false;
				pendingExecutor = null;
				// A peer's new target can arrive before the new relay's Next in the same batch.
				sender.World.RunSynchronously(AfterEdit, immediatellyIfPossible: true);
			} else End(null);
		}

		private void AfterEdit() {
			if (!ended && !Connected()) End(null);
		}

		private void End(IDestroyable _) {
			if (ended) return;
			ended = true;
			Routes.Remove(impulse);
			Routes.Remove(flow.End);
			sender.Destroyed -= End;
			flow.Node.Destroyed -= End;
			foreach (var member in Members) member.Changed -= Changed;
			stamp.Value.OnValueChange -= Timestamp;
			observer?.Dispose();
			PulseOwnership.Retire(entry);
			PulseOwnership.Retire(exit);
		}

		private bool Connected() => Follow(impulse, flow.Node.GetOperation(0)) && Follow(flow.End, destination);

		// The proxy edit assigns the targets before it builds the relay UI. Check connectivity
		// immediately, then require a fresh, authored wire for each hop when binding the UI.
		private static bool Follow(ISyncRef output, INodeOperation end, List<Segment> path = null, ProtoFluxImpulseProxy proxy = null) {
			HashSet<ContinuationRelay> seen = null;
			while (!output.IsDriven && output.Target is INodeOperation target) {
				if (path != null) {
					if (proxy?.NodeImpulse.Target != output || PulseOwnership.Receipt(proxy.Wire.Target) is not { } receipt) return false;
					path.Add((proxy, target, receipt));
				}
				if (target == end) return true;
				if (target is not ContinuationRelay relay || !(seen ??= new()).Add(relay)) break;
				output = relay.Next;
				if (path != null) proxy = relay.GetVisual()?.GetFixedImpulseProxy(nameof(relay.Next));
			}
			return false;
		}

		internal Observer Bind(ProtoFluxImpulseProxy source) {
			if (source.NodeImpulse.Target != impulse) return null;
			var path = new List<Segment>();
			if (!Follow(impulse, flow.Node.GetOperation(0), path, source)) return null;
			int incoming = path.Count;
			var tail = flow.Node.GetVisual()?.GetFixedImpulseProxy("LoopEnd");
			if (!Follow(flow.End, destination, path, tail) || !Current(path, incoming)) return null;
			observer?.Dispose();
			observer = new Observer(path, () => Current(path, incoming));
			firstBind = false;
			if (pending) {
				pending = false;
				observer.Publish(pendingExecutor);
				pendingExecutor = null;
			}
			return observer;
		}

		private bool Current(List<Segment> path, int incoming) {
			if (sender.IsRemoved || flow.Node.IsRemoved || writer.IsRemoved || clock.IsRemoved || stamp.IsRemoved ||
				ended || !flow.Node.Enabled || !writer.Enabled ||
				!clock.Enabled || !flow.Node.Slot.IsActive || !writer.Slot.IsActive || !clock.Slot.IsActive || stamp.Value.IsLinked ||
				flow.Start.Target != writer.GetOperation(0) || flow.Count.Target != null || flow.Reverse.Target != null || flow.Iteration.Target != null ||
				writer.Global.Target != stamp || writer.Value.Target != clock || writer.OnWritten.Target != null || writer.OnFail.Target != null ||
				sender.Group is not { IsValid: true, IsBuilt: true } group || flow.Node.Group != group || writer.Group != group ||
				clock.Group != group) return false;
			foreach (var member in Members)
				if (member.IsLinked) return false;
			// An unrelated stock edit may connect a second caller to the forwarder or its writer.
			// A timestamp then cannot identify this edge, even if its own references are unchanged.
			var operation = flow.Node.GetOperation(0).MappedOperation;
			var write = writer.GetOperation(0).MappedOperation;
			if (operation == null || write == null || WirePulseIndex.Of(operation) is not { } index ||
				!index.HasOnlySender(write, flow.Node.NodeInstance)) return false;
			for (int i = 0; i < path.Count; i++) {
				var (proxy, target, receipt) = path[i];
				if (proxy.IsRemoved || receipt.IsRemoved || proxy.NodeImpulse.Target?.Target != target ||
					proxy.Node.Target is not { Enabled: true } node || node.Group != group || !node.Slot.IsActive ||
					target.MappedOperation is not { } mapped || PulseOwnership.Receipt(proxy.Wire.Target) != receipt ||
					(i < incoming && !index.HasOnlySender(mapped, node.NodeInstance))) return false;
			}
			return true;
		}
	}

	internal static bool Owns(ProtoFluxImpulseProxy source) => source.NodeImpulse.Target is { } output && Routes.TryGetValue(output, out _);

	internal static bool TryBind(ProtoFluxImpulseProxy source, out Observer observer) {
		observer = null;
		if (!Routes.TryGetValue(source.NodeImpulse.Target, out var route)) return false;
		observer = route.Bind(source);
		return true;
	}

	// Only the report author subscribes. While it publishes, each marker tells other
	// modded executors to use the same reports as stock executors. The receipt ids reject copies.
	internal static bool IsPublishing(Slot receipt) =>
		receipt.GetComponent<ValueField<RefID>>() is { } marker && marker.Value.Value == marker.ReferenceID;

	internal sealed class Observer : IDisposable {
		private readonly Func<bool> current;
		private readonly List<Segment> path;
		private readonly ValueField<RefID>[] markers;
		private bool disposed;
		internal Observer(List<Segment> path, Func<bool> current) {
			this.current = current;
			this.path = path;
			markers = new ValueField<RefID>[path.Count];
			try {
				for (int i = 0; i < path.Count; i++) markers[i] = Marker(path[i].Receipt);
			} catch { Dispose(); throw; }
		}
		private static ValueField<RefID> Marker(Slot receipt) {
			var marker = receipt.AttachComponent<ValueField<RefID>>();
			marker.Value.Value = marker.ReferenceID;
			return marker;
		}
		internal bool Current() => !disposed && !Array.Exists(markers, static m => m.IsRemoved) && current();
		internal void Publish(User executor) {
			if (!Current()) { Dispose(); return; }
			var journey = WirePulseTrace.NewJourney();
			foreach (var (proxy, target, receipt) in path)
				WirePulseVisuals.EnqueueWithReceipt(proxy.World, proxy.Node.Target.NodeInstance, target.MappedOperation,
					proxy.ImpulseType.Value == ImpulseType.Continuation, journey, receipt, executor);
		}
		public void Dispose() {
			if (disposed) return;
			disposed = true;
			foreach (var marker in markers) PulseOwnership.Retire(marker);
		}
	}
}

// The receipt author publishes stock reports. A direct wire can also use its receiver's ImpulseDisplay tick.
internal sealed class NativePulseObservations {
	private const string Presence = "ProtoFluxOverhaul.PulseObserver/";
	private static int reportedFailure;
	private Slot root;
	private readonly Dictionary<ProtoFluxImpulseProxy, Observation> active = new();

	internal static void Refresh(ref NativePulseObservations session, World world, Dictionary<ProtoFluxImpulseProxy, Slot> receipts) {
		if (WirePulseTrace.Enabled && world.Session != null && world.LocalUser != null && !world.IsDestroyed && receipts.Count > 0) {
			session ??= new();
			if (session.BindReceipts(world, receipts)) return;
		}
		Clear(ref session);
	}

	private bool BindReceipts(World world, Dictionary<ProtoFluxImpulseProxy, Slot> receipts) {
		// A refresh can touch every wire in a world. Retire only bindings that left the snapshot.
		foreach (var (proxy, observation) in active) {
			if (receipts.TryGetValue(proxy, out var token) && observation.Current(token)) continue;
			active.Remove(proxy);
			observation.Dispose();
		}
		bool eligible = false;
		foreach (var (proxy, receipt) in receipts) {
			if (proxy.IsRemoved || receipt.IsRemoved || proxy.Wire.Target is not { IsRemoved: false, IsLocalElement: false } wire) continue;
			eligible = true;
			if (root == null || root.IsRemoved) {
				root = world.RootSlot.AddSlot(Presence + world.LocalUser.ReferenceID, false);
				root.DestroyWhenUserLeaves(world.LocalUser);
			}
			if (active.ContainsKey(proxy) || (!StockPulseReports.Owns(proxy) &&
				(PulseOwnership.OwningNode(proxy.NodeImpulse.Target?.Target) is not ImpulseDisplay || receipt.GetAllocatingUser() != world.LocalUser))) continue;
			if (Observation.TryBind(proxy, wire, receipt) is { } observation) active.Add(proxy, observation);
		}
		return eligible;
	}

	internal static void Clear(ref NativePulseObservations current) {
		var session = current;
		if (session == null) return;
		current = null;
		foreach (var observation in session.active.Values) observation.Dispose();
		session.root.FilterWorldElement()?.Destroy();
	}

	private static bool Traces(User executor) {
		if (executor.IsLocalUser) return true;
		var marker = executor.World.RootSlot.FindChild(Presence + executor.ReferenceID);
		return marker is { PersistentSelf: false } && marker.GetAllocatingUser() == executor &&
			marker.GetComponent<DestroyOnUserLeave>()?.TargetUser.Target == executor;
	}

	private sealed class Observation(ProtoFluxImpulseProxy proxy, ProtoFluxWireManager wire, Slot receipt,
		INodeOperation operation, INode source, IOperation target) {
		private readonly Slot wireSlot = wire.Slot;
		private readonly Slot receiver = wire.ConnectPoint.Target;
		private readonly ProtoFluxNodeVisual receiverVisual = wire.ConnectPoint.Target.GetComponentInParents<ProtoFluxNodeVisual>();
		private readonly int rebuild = proxy.Node.Target.Group.RebuildCount;
		private readonly double since = wire.World.Time.WorldTime;
		private readonly ISyncRef impulse = proxy.NodeImpulse.Target;
		private ImpulseDisplay display;
		private SyncRef<Slot> timelineRoot;
		private SyncRef<Text> debugText;
		private Slot timeline;
		private Text label;
		private StockPulseReports.Observer report;
		private Slot pendingIndicator;
		private bool disposed;

		internal static Observation TryBind(ProtoFluxImpulseProxy proxy, ProtoFluxWireManager wire, Slot receipt) {
			if (proxy.NodeImpulse.Target?.Target is not INodeOperation { MappedOperation: { } target } operation ||
				proxy.Node.Target?.NodeInstance is not { } source || proxy.Node.Target.Group?.IsValid != true) return null;
			var observation = new Observation(proxy, wire, receipt, operation, source, target);
			try {
				if (StockPulseReports.TryBind(proxy, out observation.report)) {
					// The entry reports both segments. Wait for its stock group and both wire proxies.
					if (observation.report == null) return null;
				} else if (observation.receiverVisual?.Node.Target is not ImpulseDisplay display || !observation.BindDisplay(display)) return null;
				wire.ConnectPoint.Changed += observation.ConnectionChanged;
				observation.impulse.Changed += observation.ConnectionChanged;
				receipt.OnPrepareDestroy += observation.Removed;
				wire.Slot.OnPrepareDestroy += observation.Removed;
				return observation;
			} catch (Exception error) {
				observation.Dispose();
				Logger.ErrorOnce(ref reportedFailure, "Failed to bind a stock pulse observation", error);
				return null;
			}
		}

		private bool BindDisplay(ImpulseDisplay display) {
			this.display = display;
			timelineRoot = display.GetSyncMember("_timelineRoot") as SyncRef<Slot>;
			debugText = display.GetSyncMember("_debugText") as SyncRef<Text>;
			timeline = timelineRoot?.Target;
			label = debugText?.Target;
			if (!DisplayCurrent()) return false;
			timeline.ChildAdded += IndicatorAdded;
			return true;
		}

		private bool DisplayCurrent() =>
			!display.IsRemoved && timeline is { IsRemoved: false } && label is { IsRemoved: false } &&
			timelineRoot.Target == timeline && debugText.Target == label && WirePulseIndex.Of(target)?.HasOnlySender(target, source) == true &&
			timeline.GetComponentInParents<ProtoFluxNodeVisual>() == receiverVisual && label.Slot.GetComponentInParents<ProtoFluxNodeVisual>() == receiverVisual;

		internal bool Current(Slot token) => !disposed && receipt == token && !receipt.IsRemoved && !proxy.IsRemoved &&
			!wire.IsRemoved && proxy.Wire.Target == wire && wire.ConnectPoint.Target == receiver &&
			proxy.NodeImpulse.Target == impulse && impulse.Target == operation && operation.MappedOperation == target &&
			proxy.Node.Target is { } sender && sender.NodeInstance == source && sender.Group is { IsValid: true, IsBuilt: true } group &&
			group.RebuildCount == rebuild && (report?.Current() ?? DisplayCurrent());

		private void Removed(Slot _) => Dispose();
		private void ConnectionChanged(IChangeable _) {
			if (wire.ConnectPoint.Target != receiver || impulse.Target != operation) Dispose();
		}

		private void IndicatorAdded(Slot parent, Slot indicator) {
			// A slot's parent can resolve before its Image, name and rect offsets in the same inbound batch.
			if (disposed || indicator.IsLocalElement || indicator.GetAllocatingUser() is not { IsLocalUser: false } executor) return;
			bool queued = pendingIndicator != null;
			pendingIndicator = indicator;
			if (!queued) wire.World.RunSynchronously(ReadIndicator);
		}

		private void ReadIndicator() {
			// The native label carries the last tick in this update. Do at most one read for a hot wire.
			var indicator = pendingIndicator;
			pendingIndicator = null;
			if (disposed || indicator.IsRemoved || indicator.Parent != timeline || indicator.PersistentSelf ||
				indicator.Name != "Indicator" || indicator.GetComponent<Image>() == null ||
				indicator.GetComponent<RectTransform>() is not { } rect ||
				rect.OffsetMin.Value != new float2(-1f) || rect.OffsetMax.Value != new float2(1f) ||
				indicator.GetAllocatingUser() is not { } executor || label is not { IsRemoved: false }) return;
			// Display writes the executor and the world time alongside the tick. A late packet from before a
			// reconnect, or a stale tick from the initial world snapshot, must not light the current wire.
			if (!WirePulseTrace.Enabled || !MatchesTick(label.Content.Value, executor.UserName, since) ||
				Traces(executor) || !Current(PulseOwnership.Receipt(wire))) return;
			WirePulseTrace.ObserveDisplay(wire.World, source, target, proxy.ImpulseType.Value == ImpulseType.Continuation, executor);
		}

		private static readonly NumberFormatInfo Comma = new() { NumberDecimalSeparator = "," };

		private static bool MatchesTick(string label, string user, double since) {
			const string who = ">User:</color> ", when = ">Time</color>: ";
			var text = label.AsSpan();
			Span<Range> lines = stackalloc Range[3];
			if (string.IsNullOrEmpty(user) || text.Split(lines, '\n') != 3) return false;
			var first = text[lines[0]];
			var second = text[lines[1]];
			int name = first.IndexOf(who), stamp = second.IndexOf(when);
			if (name < 0 || stamp < 0 || !first[(name + who.Length)..].SequenceEqual(user)) return false;
			var value = second[(stamp + when.Length)..];
			return double.TryParse(value, NumberStyles.Float, value.Contains(',') ? Comma : NumberFormatInfo.InvariantInfo, out double time)
				&& double.IsFinite(time) && time > since;
		}

		internal void Dispose() {
			if (disposed) return;
			disposed = true;
			wire.ConnectPoint.Changed -= ConnectionChanged;
			impulse.Changed -= ConnectionChanged;
			receipt.OnPrepareDestroy -= Removed;
			wireSlot.OnPrepareDestroy -= Removed;
			if (timeline != null) timeline.ChildAdded -= IndicatorAdded;
			report?.Dispose();
		}
	}
}
