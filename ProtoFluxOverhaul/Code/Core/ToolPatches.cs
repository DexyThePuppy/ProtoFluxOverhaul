using System.Reflection.Emit;

using Renderite.Shared;

namespace ProtoFluxOverhaul;

// Replace unstyled visuals under the selecting user's allocation. Keep other
// stylers' work, template items, held nodes and in-progress wire edits intact.
internal static class SelectionRebuild {
	// Selection entries the last MarkSelection took out to rebuild. Rebuild adds the new visuals about two updates later.
	[ThreadStatic] private static int removed;

	internal static int TakeRemoved() {
		int count = removed;
		removed = 0;
		return count;
	}

	[HarmonyPatch(typeof(ProtoFluxTool), "MarkSelection")]
	private static class SelectionPatch {
		private static bool Prepare() => ModuleHost.Has(PfoFeatures.Wires | PfoFeatures.Nodes);

		// Collects the visuals this call is about to mark. One that is already marked is someone's selection.
		private static void Prefix(SyncRefList<ProtoFluxNodeVisual> ____selectedNodes, out HashSet<ProtoFluxNodeVisual> __state) {
			__state = null;
			if (!Config.GetValue(ENABLED) || !Config.GetValue(AUTO_REBUILD_SELECTED_NODES) || !Permissions.IsLocalSelection(____selectedNodes)) return;
			for (int i = 0; i < ____selectedNodes.Count; i++) {
				var entry = ____selectedNodes.GetElement(i);
				if (Permissions.IsLocalPick(entry) && entry.Target is { IsRemoved: false, IsSelected.Value: false } visual &&
					!StyleTag.Here(visual.Slot)) (__state ??= new()).Add(visual);
			}
		}

		private static void Postfix(SyncRefList<ProtoFluxNodeVisual> ____selectedNodes, HashSet<ProtoFluxNodeVisual> __state) {
			removed = 0;
			try {
				if (__state is not { Count: > 0 } || !Config.GetValue(ENABLED) || !Config.GetValue(AUTO_REBUILD_SELECTED_NODES)) return;

				bool nodesModule = ModuleHost.Has(PfoFeatures.Nodes);
				HashSet<ProtoFluxNode> unstyled = null;
				List<Slot> copies = null;
				foreach (var visual in __state) {
					if (visual.IsRemoved || !visual.IsSelected.Value || visual.Node.Target is not { IsRemoved: false } node ||
						unstyled?.Contains(node) == true || !CanRebuild(node, visual, nodesModule, __state)) continue;
					(unstyled ??= new()).Add(node);
					foreach (var child in node.Slot.Children)
						if (child.Name == ProtoFluxNodeVisual.SLOT_NAME) (copies ??= new()).Add(child);
				}
				if (copies == null) return;
				removed = ____selectedNodes.RemoveAll(entry => Permissions.IsLocalPick(entry) && entry.Target?.Node.Target is { } node && unstyled.Contains(node));
				// The world owns the callback so removing the tool cannot leave the nodes packed.
				Remove(copies[0].World, copies, () => Rebuild(unstyled, ____selectedNodes));
			} catch (Exception e) {
				Logger.Error("Failed to rebuild selected nodes", e);
			}
		}
	}

	// EnsureVisual adopts the first child with the reserved name. If the name is shared by
	// unrelated content we cannot safely replace the UI. Multiple real copies move together.
	private static bool CanRebuild(ProtoFluxNode node, ProtoFluxNodeVisual selected, bool nodesModule, HashSet<ProtoFluxNodeVisual> marked) {
		if (selected.Slot.Parent != node.Slot || selected.Slot.Name != ProtoFluxNodeVisual.SLOT_NAME ||
			node.Slot.GetComponent<Grabbable>() is { IsGrabbed: true }) return false;
		foreach (var child in node.Slot.Children) {
			if (child.Name != ProtoFluxNodeVisual.SLOT_NAME) continue;
			if (child.GetComponent<ProtoFluxNodeVisual>() is not { } visual || visual.Node.Target != node ||
				!Rebuildable(visual, nodesModule, marked)) return false;
		}
		return true;
	}

	private static void Rebuild(HashSet<ProtoFluxNode> nodes, SyncRefList<ProtoFluxNodeVisual> selection) {
		var rebuilt = new List<ProtoFluxNode>();
		var mine = new List<ProtoFluxNode>();
		foreach (var node in nodes) {
			if (node.IsRemoved) continue;
			try {
				var visual = node.EnsureVisual();
				rebuilt.Add(node);
				if (visual.Slot.GetAllocatingUser()?.IsLocalUser == true) mine.Add(node);
				if (Permissions.IsLocalSelection(selection)) {
					selection.Add(visual);
					visual.IsSelected.Value = true;
				}
			} catch (Exception e) {
				Logger.Error("Failed to rebuild a selected node", e);
			}
		}
		Relink(rebuilt);
		if (mine.Count == 0) return;
		// Two users who rebuild one node at once each add a visual, and the other's can arrive late. So check twice.
		var world = mine[0].World;
		world.RunInUpdates(30, () => Deduplicate(mine, selection));
		world.RunInUpdates(150, () => Deduplicate(mine, selection));
	}

	// Saved copies and headless hosts can carry tags without a current styler.
	private static bool Rebuildable(ProtoFluxNodeVisual visual, bool nodesModule, HashSet<ProtoFluxNodeVisual> marked) {
		var slot = visual.Slot;
		if (StyleTag.Here(slot) || Busy(visual, marked) || FavoriteTemplates.InTemplate(slot)) return false;
		if (!StyleTag.Has(slot)) return true;
		var owner = slot.GetAllocatingUser();
		if (owner == null || owner.HeadDevice == HeadOutputDevice.Headless) return true;
		// A tag that names someone other than the allocator came along on a copy, a spawned item or a saved world.
		if (!owner.IsLocalUser) return !StyleTag.By(slot, owner);
		// Without the Nodes module the local user's own node has nothing to restyle. The exception is a node that came
		// with someone else's saved world, which HasPermission doesn't count as theirs.
		return nodesModule || !Permissions.HasPermission(visual);
	}

	// Selected by someone else, or a wire is being dragged out of it.
	private static bool Busy(ProtoFluxNodeVisual visual, HashSet<ProtoFluxNodeVisual> marked) =>
		visual.IsSelected.Value && !marked.Contains(visual) || visual.Slot.FindChildInHierarchy("TempWire") != null;

	// Concurrent rebuilds converge on the host's Grabbable. While that is pending,
	// yield to older copies and to clients without the mod.
	private static void Deduplicate(List<ProtoFluxNode> nodes, SyncRefList<ProtoFluxNodeVisual> selection) {
		var nodesToRelink = new List<ProtoFluxNode>();
		var nodesToRebuild = new List<(ProtoFluxNode Node, bool Selected)>();
		var copies = new List<Slot>();
		var visuals = new List<ProtoFluxNodeVisual>();
		foreach (var node in nodes) {
			if (node.IsRemoved) continue;
			visuals.Clear();
			foreach (var child in node.Slot.Children)
				foreach (var component in child.Components)
					if (component is ProtoFluxNodeVisual visual && visual.Node.Target == node) visuals.Add(visual);
			if (visuals.Count > 1) Resolve(node);
		}

		void Resolve(ProtoFluxNode node) {
			var grabbable = node.Slot.GetComponent<Grabbable>();
			var holder = grabbable == null ? null : visuals.Find(visual => visual.Slot.GetComponent<DestroyProxy>(proxy => proxy.DestroyTarget.Target == grabbable) != null);
			bool localHolder = holder?.Slot.GetAllocatingUser()?.IsLocalUser == true;
			var toRemove = visuals.FindAll(visual => {
				if (visual.IsRemoved || visual == holder) return false;
				bool mine = visual.Slot.GetAllocatingUser()?.IsLocalUser == true;
				return holder != null
					? mine || (localHolder && !StyleTag.Has(visual.Slot))
					: mine && visuals.Exists(other => other != visual && !other.IsRemoved && (!StyleTag.Has(other.Slot) || other.ReferenceID.CompareTo(visual.ReferenceID) < 0));
			});
			if (toRemove.Count == 0) return;
			// A display drive into a discarded copy would leave the survivor stale.
			bool rebuild = ReferencesAnyVisual(node, toRemove);
			if (rebuild) toRemove = visuals.FindAll(static visual => !visual.IsRemoved);
			bool selected = false;
			foreach (var visual in toRemove) {
				selected |= Permissions.IsLocalSelection(selection) &&
					selection.RemoveAll(entry => entry.Target == visual && Permissions.IsLocalPick(entry)) > 0;
				copies.Add(visual.Slot);
			}
			nodesToRelink.Add(node);
			if (rebuild) nodesToRebuild.Add((node, selected));
			// The selection follows the copy that stays.
			else if (selected && (holder ?? visuals.Find(visual => !visual.IsRemoved && !toRemove.Contains(visual))) is { } kept && selection.AddUnique(kept))
				kept.IsSelected.Value = true;
		}
		if (nodesToRelink.Count == 0) return;
		Remove(nodesToRelink[0].World, copies, () => {
			foreach (var (node, selected) in nodesToRebuild) {
				if (node.IsRemoved) continue;
				try {
					var visual = node.EnsureVisual();
					if (selected && Permissions.IsLocalSelection(selection) && selection.AddUnique(visual)) visual.IsSelected.Value = true;
				} catch (Exception e) {
					Logger.Error("Failed to rebuild a display node", e);
				}
			}
			Relink(nodesToRelink);
		});
	}

	// True if the node references something in these copies: a display's drive or an impulse display's timeline.
	private static bool ReferencesAnyVisual(ProtoFluxNode node, List<ProtoFluxNodeVisual> copies) =>
		node.SyncMembers.Any(member => member is ISyncRef { Target: { } target } && copies.Exists(copy => target.IsChildOfElement(copy.Slot)));

	// Detach display drives one update before destruction or peers receive only the deletion. Wait for the
	// Grabbables to disappear before rebuilding.
	private static void Remove(World world, List<Slot> copies, Action then) {
		foreach (var copy in copies) {
			if (copy.GetComponent<ProtoFluxNodeVisual>() is { Node.Target: IProtoFluxNodePackUnpackListener } visual) visual.Node.Target = null;
		}
		var update = world.Time.LocalUpdateIndex;
		void DestroyCopies() {
			if (world.Time.LocalUpdateIndex == update) {
				world.RunInUpdates(1, DestroyCopies);
				return;
			}
			foreach (var copy in copies) {
				if (!copy.IsRemoved) copy.Destroy();
			}
			world.RunInUpdates(1, then);
		}
		world.RunInUpdates(1, DestroyCopies);
	}

	// Mark broken wires and reference arrows dirty once per group. Otherwise
	// the engine can drop a connection when the rebuilt node next moves.
	private static void Relink(List<ProtoFluxNode> nodes) {
		var groups = new HashSet<ProtoFluxNodeGroup>();
		foreach (var node in nodes) {
			if (!node.IsRemoved && node.Group is { } group) groups.Add(group);
		}
		var targets = new HashSet<ProtoFluxNode>(nodes);
		Action<Component> relink = component => {
			if (component is ProtoFluxElementProxy proxy ? Broken(proxy) : component is ProtoFluxReferenceProxy { CurrentTarget: { } target } && targets.Contains(target))
				component.MarkChangeDirty();
		};
		foreach (var group in groups) {
			foreach (var node in group.Nodes) {
				if (node.IsRemoved) continue;
				foreach (var child in node.Slot.Children)
					if (child.Name == ProtoFluxNodeVisual.SLOT_NAME && child.GetComponent<ProtoFluxNodeVisual>()?.Node.Target == node)
						child.ForeachComponentInChildren(relink);
			}
		}
	}

	// A wire whose far end was destroyed with an old visual, or a connection whose wire the engine dropped because of it.
	private static bool Broken(ProtoFluxElementProxy proxy) => proxy switch {
		ProtoFluxInputProxy input => Broken(input.Wire.Target, input.NodeInput.Target?.Target),
		ProtoFluxImpulseProxy impulse => Broken(impulse.Wire.Target, impulse.NodeImpulse.Target?.Target),
		_ => false
	};

	private static bool Broken(ProtoFluxWireManager wire, IWorldElement target) => wire != null ? wire.ConnectPoint.Target == null : target != null;

	// A display stops following its input whenever one of its visuals is destroyed, even when another copy is left. That
	// happens when a duplicate is removed, and when a rebuild's removal reaches a slower client after the new visual.
	[HarmonyPatch(typeof(ProtoFluxNodeVisual), "OnDestroy")]
	private static class DestroyPatch {
		private static void Postfix(ProtoFluxNodeVisual __instance) {
			try {
				if (__instance.Node.Target is not { IsRemoved: false } node || node is not IProtoFluxNodePackUnpackListener listener) return;
				foreach (var child in node.Slot.Children) {
					if (child == __instance.Slot || child.IsRemoved || child.Name != ProtoFluxNodeVisual.SLOT_NAME ||
						child.GetComponent<ProtoFluxNodeVisual>()?.Node.Target != node) continue;
					listener.PackStateChanged(false);
					break;
				}
			} catch (Exception e) {
				Logger.Error("Failed to keep a display updating", e);
			}
		}
	}
}

// A dynamic input can have no default. Avoid unboxing null as a value
// so OnSecondaryPress still reaches CleanupDraggedWire.
[HarmonyPatch(typeof(ProtoFluxTool), nameof(ProtoFluxTool.OnSecondaryPress))]
internal static class SecondaryPressSafety {
	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) {
		var getDefault = AccessTools.PropertyGetter(typeof(ProtoFluxInputProxy), nameof(ProtoFluxInputProxy.DefaultValue));
		var setValue = AccessTools.PropertySetter(typeof(IInput), nameof(IInput.BoxedValue));
		int matches = 0;
		bool afterDefault = false;
		foreach (var instruction in instructions) {
			if (afterDefault && instruction.Calls(setValue)) {
				instruction.opcode = OpCodes.Call;
				instruction.operand = AccessTools.DeclaredMethod(typeof(SecondaryPressSafety), nameof(SetDefault));
				matches++;
			}
			afterDefault = instruction.Calls(getDefault);
			yield return instruction;
		}
		if (matches != 1) throw new NotSupportedException($"Expected one input default assignment in OnSecondaryPress, found {matches}.");
	}

	private static void SetDefault(IInput input, object value) {
		if (value == null && input.InputType() is { IsValueType: true } type && Nullable.GetUnderlyingType(type) == null) return;
		input.BoxedValue = value;
	}
}

// Both feedback modules listen to the same tool. Capture a cut or deletion once, even when both are installed.
[HarmonyPatch]
internal static class ToolFeedback {
	internal static Action<Slot, bool> ConnectorPulsed;

	internal static void PulseConnector(Slot point, bool networked) {
		try { ConnectorPulsed?.Invoke(point, networked); }
		catch (Exception e) { Logger.Error("Connector pulse effect failed", e); }
	}

	internal static Action<Slot, string, float3?> PlaySound;
	internal static Action<ProtoFluxElementProxy> Grab;
	internal static Action<ProtoFluxWireManager> Cut;
	internal static Action<ProtoFluxNode, ISyncRef> Connect;
	internal static Action<ProtoFluxNode, ISyncRef> WireConnected;
	internal static Action<Slot> Create;
	internal static Func<Slot, NodeArea> Measure;
	internal static Action<World, string, NodeArea> PlayParticles;
	internal readonly record struct NodeArea(float3 Center, floatQ Rotation, float Scale, float2? CanvasSize);

	private static bool Prepare() => ModuleHost.Has(PfoFeatures.Sounds | PfoFeatures.Particles);
	private static bool Particles => PlayParticles != null && Config.GetValue(PARTICLES);
	private const int MaxParticles = 16;

	private static void Sound(Slot slot, string role, float3? position = null) {
		try { PlaySound?.Invoke(slot, role, position); }
		catch (Exception e) { Logger.Error(role + " sound failed", e); }
	}

	[HarmonyPostfix, HarmonyPatch(typeof(ProtoFluxTool), nameof(ProtoFluxTool.StartDraggingWire))]
	private static void Grabbed(ProtoFluxTool __instance, ProtoFluxElementProxy proxy) {
		try {
			if (proxy is not { IsRemoved: false } || !Permissions.IsLocalTool(__instance) || !Config.GetValue(ENABLED)) return;
			Sound(proxy.Slot, "Grab");
			if (Particles) Grab(proxy);
		} catch (Exception e) { Logger.Error("Wire grab feedback failed", e); }
	}

	// Only the cutting client fills the set. The stock release returns it to the pool.
	[HarmonyPrefix, HarmonyPatch(typeof(ProtoFluxTool), nameof(ProtoFluxTool.OnPrimaryRelease))]
	private static void Cutting(SyncRef<Slot> ____currentCutLine, HashSet<ProtoFluxWireManager> ____cutWires) {
		try {
			if (____currentCutLine.Target == null || ____cutWires == null || !Config.GetValue(ENABLED)) return;
			bool particles = Particles;
			if (!particles && (PlaySound == null || !Config.GetValue(WIRE_SOUNDS))) return;
			int count = 0;
			foreach (var wire in ____cutWires) {
				if (wire is not { IsRemoved: false }) continue;
				if (count++ == 0) Sound(wire.Slot, "Delete");
				if (!particles) break;
				Cut(wire);
				if (count == MaxParticles) break;
			}
		} catch (Exception e) { Logger.Error("Wire cut feedback failed", e); }
	}

	// Only the local tool or cast menu creates undoable connections.
	[HarmonyPatch]
	private static class Connected {
		private static bool Prepare() => ToolFeedback.Prepare() || ModuleHost.Has(PfoFeatures.Wires);
		private static IEnumerable<System.Reflection.MethodBase> TargetMethods() {
			yield return AccessTools.Method(typeof(ProtoFluxNode), nameof(ProtoFluxNode.TryConnectInput));
			yield return AccessTools.Method(typeof(ProtoFluxNode), nameof(ProtoFluxNode.TryConnectImpulse));
			if (ToolFeedback.Prepare()) yield return AccessTools.Method(typeof(ProtoFluxNode), nameof(ProtoFluxNode.TryConnectReference));
		}

		private static void Prefix(ISyncRef __0, out IWorldElement __state) => __state = __0?.Target;

		private static void Postfix(ProtoFluxNode __instance, ISyncRef __0, bool __result, bool undoable, IWorldElement __state) {
			try {
				if (!__result || !undoable || __instance.IsRemoved || !Config.GetValue(ENABLED)) return;
				if (__0?.Target != __state) WireConnected?.Invoke(__instance, __0);
				Sound(__instance.Slot, "Connect");
				if (Particles) Connect(__instance, __0);
			} catch (Exception e) { Logger.Error("Connection feedback failed", e); }
		}
	}

	// Capture before release, play only for nodes the engine actually destroyed.
	[HarmonyPrefix, HarmonyPatch(typeof(Grabber), nameof(Grabber.DestroyGrabbed))]
	private static void Deleting(Grabber __instance, out SlimList<(Slot Node, float3 Position, NodeArea Area)> __state) {
		__state = default;
		try {
			if (!__instance.IsUnderLocalUser || __instance.World.Focus == World.WorldFocus.Background || !Config.GetValue(ENABLED)) return;
			bool particles = Particles, sound = PlaySound != null && Config.GetValue(NODE_SOUNDS);
			if (!particles && !sound) return;
			foreach (var grabbed in __instance.GrabbedObjects) {
				if (grabbed?.Slot is not { IsRemoved: false } slot || slot.GetComponent<ProtoFluxNode>() == null) continue;
				__state.Add((slot, sound && __state.Count == 0 ? slot.GlobalPosition : default, particles ? Measure(slot) : default));
				if (!particles || __state.Count == MaxParticles) break;
			}
		} catch (Exception e) { Logger.Error("Capturing deleted nodes failed", e); }
	}

	[HarmonyPostfix, HarmonyPatch(typeof(Grabber), nameof(Grabber.DestroyGrabbed))]
	private static void Deleted(Grabber __instance, SlimList<(Slot Node, float3 Position, NodeArea Area)> __state) {
		if (__state.Count == 0 || __instance is not { IsRemoved: false }) return;
		try {
			var first = __state[0];
			if (first.Node.IsRemoved) Sound(__instance.Slot, "NodeDelete", first.Position);
			foreach (var (node, _, area) in __state)
				if (node.IsRemoved && area.Scale != 0) PlayParticles?.Invoke(__instance.World, "NodeDelete", area);
		} catch (Exception e) { Logger.Error("Node deletion feedback failed", e); }
	}

	[HarmonyPostfix, HarmonyPatch(typeof(ProtoFluxTool), "GenerateSlotNode")]
	private static void Created(ProtoFluxTool __instance, Slot __result) {
		try {
			if (__result is not { IsRemoved: false } || !Permissions.IsLocalTool(__instance) || !Config.GetValue(ENABLED)) return;
			if (PlaySound != null && Config.GetValue(NODE_SOUNDS)) PlayCreation(__result);
			if (Particles) Create(__result);
		} catch (Exception e) { Logger.Error("Node creation feedback failed", e); }

		static void PlayCreation(Slot slot) => slot.World.RunSynchronously(() => {
			if (slot.GetComponent<ProtoFluxNode>() != null) Sound(slot, "NodeCreate");
		}, updatable: slot);
	}
}
