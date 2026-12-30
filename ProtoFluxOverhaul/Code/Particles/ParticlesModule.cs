using NodeArea = ProtoFluxOverhaul.ToolFeedback.NodeArea;

using FrooxEngine.PhotonDust;
using FrooxEngine.UIX;

namespace ProtoFluxOverhaul;

public sealed class ParticlesModule : IPfoModule {
	public PfoFeatures Feature => PfoFeatures.Particles;

	public void Initialize() {
		FavoriteTemplates.OnChange(TemplateKind.Particles, ParticleEffects.Share);
		ToolFeedback.ConnectorPulsed = ParticleEffects.Pulse;
		ToolFeedback.Grab = static proxy => ParticleEffects.Play(proxy.ConnectPoint.Target, "Grab", tinted: true);
		ToolFeedback.Cut = ParticleEffects.Cut;
		ToolFeedback.Connect = Connect;
		ToolFeedback.Create = NodeCreatedAt;
		ToolFeedback.Measure = ParticleEffects.Measure;
		ToolFeedback.PlayParticles = ParticleEffects.PlayNode;
	}

	// Wait for the stock wire and canvas layout before positioning the emitters.
	private static void Connect(ProtoFluxNode node, ISyncRef element) =>
		node.World.RunInUpdates(3, () => ParticleEffects.Connected(node, element));

	private static void NodeCreatedAt(Slot slot) => slot.World.RunInUpdates(3, () => {
		if (!slot.IsRemoved && slot.GetComponent<ProtoFluxNode>() != null)
			ParticleEffects.PlayNode(slot.World, "NodeCreate", ParticleEffects.Measure(slot));
	});
}

// Short-lived emitters feed the template's shared systems. Bursts above the network limit play locally.
internal static class ParticleEffects {
	// How long a play's slot lives. It has to outlast the network delay, or some clients never start the emitters.
	// An emitter's Rate emits for this long too.
	private const float EmitSeconds = 0.5f;
	// The most networked plays alive at once. Plays past this are local slots.
	private const int MaximumNetworked = 24;
	// Seconds between Pulse effects on one connector. A loop can send an impulse through a connector every update.
	private const double PulseInterval = 0.2;
	// Number of line emitters laid along a cut wire's curve.
	private const int WireSegments = 12;
	// Thickness of the box emitter over a node's canvas, before the node's scale.
	private const float AreaDepth = 0.002f;
	private static readonly string[] ColorFields = ["Color", "Color0", "Color1", "Color2", "Color3", "Color4", "Color5", "Color6", "Color7"];

	private sealed class State {
		internal int Networked;
		internal readonly Dictionary<Slot, double> Pulsed = new();
	}

	private static readonly ConditionalWeakTable<World, State> States = new();

	internal static bool Enabled => Config.GetValue(ENABLED) && Config.GetValue(PARTICLES);

	// LoadedTemplate.Effect copies an effect into the shared assets the first time it's asked for. Asking for each one
	// here keeps that copy out of the first play.
	internal static void Share(World world) {
		if (!Enabled || FavoriteTemplates.Get(world, TemplateKind.Particles) is not { } template) return;
		foreach (string role in template.EffectNames)
			template.Effect(role);
	}

	// With single set only the first emitter plays, and it gives off exactly one particle.
	private static void Emit(Slot anchor, LoadedEffect effect, colorX? tint, bool single = false) {
		foreach (var emitter in effect.Emitters) {
			if (emitter.Shared.IsRemoved) continue;
			var slot = anchor;
			if (emitter.Position != float3.Zero || emitter.Rotation != floatQ.Identity || emitter.Scale != float3.One) {
				slot = anchor.IsLocalElement ? anchor.AddLocalSlot(emitter.Shared.Slot.Name) : anchor.AddSlot(emitter.Shared.Slot.Name, false);
				slot.LocalPosition = emitter.Position;
				slot.LocalRotation = emitter.Rotation;
				slot.LocalScale = emitter.Scale;
			}
			var copy = Arm((ParticleEmitter)slot.CopyComponent(emitter.Shared), emitter, 1f);
			if (single) {
				copy.Rate.Value = 0f;
				copy.BurstOnActivatedMin.Value = 1;
				copy.BurstOnActivatedMax.Value = 1;
			}
			if (tint is { } color) {
				foreach (var field in Colors(copy))
					field.Value *= color;
			}
			if (single) return;
		}
	}

	// Plays at a connector. The effect's X axis points away from the node, along the wire, and its Y axis up the node.
	// With tinted set, the particles take the connector's color.
	internal static void Play(Slot point, string role, bool tinted = false, bool networked = true) {
		if (point == null || point.IsRemoved) return;
		var world = point.World;
		var effect = GetEffect(world, role);
		if (effect == null) return;
		if (role == "Pulse") {
			var state = States.GetOrCreateValue(world);
			double now = world.Time.WorldTime;
			if (state.Pulsed.TryGetValue(point, out double last) && now - last < PulseInterval) return;
			if (state.Pulsed.Count > 256) state.Pulsed.Clear();
			state.Pulsed[point] = now;
		}
		var node = NodeOf(point);
		var proxy = point.GetComponentInParents<ProtoFluxElementProxy>();
		var rotation = node.GlobalRotation;
		if (proxy is not { IsOutput: true }) rotation *= floatQ.AxisAngle(float3.Up, 180f);
		var anchor = CreateAnchor(world, effect, role, point.GlobalPosition, rotation, node.GlobalScale.x, networked);
		// A pulse gives off one particle, however big the template's burst is.
		Emit(anchor, effect, tinted ? proxy?.WireColor : null, single: role == "Pulse");
	}

	// Plays Connect at both ends of the wire that was connected to this input or impulse, each in its connector's color.
	internal static void Connected(ProtoFluxNode node, ISyncRef element) {
		if (node.IsRemoved || GetEffect(node.World, "Connect") == null || node.GetVisual() is not { } visual) return;
		var proxy = visual.Slot.GetComponentInChildren<IProtoFluxElementProxy>(p => p switch {
			ProtoFluxInputProxy input => input.NodeInput.Target == element,
			ProtoFluxImpulseProxy impulse => impulse.NodeImpulse.Target == element,
			ProtoFluxReferenceProxy reference => reference.NodeReference.Target == element,
			_ => false
		});
		if (proxy is ProtoFluxReferenceProxy row) Play(row.ConnectPoint.Target, "Connect");
		else if (proxy is ProtoFluxElementProxy port) {
			Play(port.ConnectPoint.Target, "Connect", tinted: true);
			var wire = port is ProtoFluxInputProxy input ? input.Wire.Target : ((ProtoFluxImpulseProxy)port).Wire.Target;
			Play(wire?.ConnectPoint.Target, "Connect", tinted: true);
		}
	}

	// The wire mesh disappears on cut. Distribute the burst along its curve by segment length and
	// interpolate the two connector colors.
	internal static void Cut(ProtoFluxWireManager wire) {
		var effect = GetEffect(wire.World, "Delete");
		if (effect == null) return;
		Span<float3> points = stackalloc float3[WireSegments + 1];
		Curve(wire, points, out var start, out var end);
		var node = NodeOf(wire.Slot);
		var anchor = CreateAnchor(wire.World, effect, "Delete", points[WireSegments / 2], node.GlobalRotation, node.GlobalScale.x, true);
		Span<float> lengths = stackalloc float[WireSegments];
		float total = 0f;
		for (int i = 0; i < points.Length; i++) {
			points[i] = anchor.GlobalPointToLocal(points[i]);
			if (i == 0) continue;
			lengths[i - 1] = MathX.Distance(in points[i - 1], in points[i]);
			total += lengths[i - 1];
		}
		if (total <= 0f) return;
		Span<colorX> tints = stackalloc colorX[WireSegments + 1];
		for (int i = 0; i < tints.Length; i++) tints[i] = MathX.LerpUnclamped(in start, in end, i / (float)WireSegments);
		foreach (var emitter in effect.Emitters) {
			if (emitter.Shared.IsRemoved) continue;
			for (int i = 0; i < WireSegments; i++) {
				var line = AddEmitter<LineEmitter>(anchor, emitter, lengths[i] / total);
				line.Point0.Value = points[i];
				line.Point1.Value = points[i + 1];
				line.Color0.Value *= tints[i];
				line.Color1.Value *= tints[i + 1];
			}
		}
	}

	// A packed node has no canvas. An unpacked node's size comes from its computed layout rect.
	internal static NodeArea Measure(Slot node) {
		var visual = node.GetComponent<ProtoFluxNode>()?.GetVisual();
		float scale = node.GlobalScale.x;
		if (visual?.Slot.GetComponent<RectTransform>() is not { } transform)
			return new NodeArea(node.GlobalPosition, node.GlobalRotation, scale, null);
		var rect = transform.ComputeGlobalComputeRect();
		var at = visual.Slot;
		return new NodeArea(at.LocalPointToGlobal(new float3(rect.Center, 0f)), at.GlobalRotation, scale, rect.size * at.GlobalScale.xy);
	}

	// Plays from a flat box that covers the node's canvas. A packed node has no canvas, so the effect plays at its slot.
	internal static void PlayNode(World world, string role, NodeArea area) {
		var effect = GetEffect(world, role);
		if (effect == null || area.Scale == 0 || !float.IsFinite(area.Scale)) return;
		var anchor = CreateAnchor(world, effect, role, area.Center, area.Rotation, area.Scale, true);
		if (area.CanvasSize is not { } size) {
			Emit(anchor, effect, null);
			return;
		}
		foreach (var emitter in effect.Emitters) {
			if (!emitter.Shared.IsRemoved) AddEmitter<BoxEmitter>(anchor, emitter, 1f).Size.Value = new float3(size / area.Scale, AreaDepth);
		}
	}

	internal static void Pulse(Slot point, bool networked) => Play(point, "Pulse", networked: networked);

	private static LoadedEffect GetEffect(World world, string role) {
		if (!Enabled || world.LocalUser == null) return null;
		var effect = FavoriteTemplates.Get(world, TemplateKind.Particles)?.Effect(role);
		return effect?.Emitters.Count > 0 ? effect : null;
	}

	private static Slot CreateAnchor(World world, LoadedEffect effect, string role, float3 position, floatQ rotation, float scale, bool networked) {
		var state = States.GetOrCreateValue(world);
		networked &= state.Networked < MaximumNetworked;
		var anchor = networked ? effect.Root.AddSlot(role, false) : effect.Root.AddLocalSlot(role);
		anchor.GlobalPosition = position;
		anchor.GlobalRotation = rotation;
		anchor.GlobalScale = float3.One * scale;
		if (networked) {
			anchor.DestroyWhenUserLeaves(world.LocalUser);
			state.Networked++;
		}
		world.RunInSeconds(EmitSeconds, () => {
			if (networked) state.Networked--;
			if (!anchor.IsRemoved) anchor.Destroy();
		});
		return anchor;
	}

	// An emitter of type T for one of the effect's emitters. A source that already is a T is copied, which keeps its
	// directions and colors. Otherwise a new T gets the source's system and first color. share scales the rate and burst.
	private static T AddEmitter<T>(Slot slot, LoadedEffect.Emitter source, float share) where T : ParticleEmitter, new() {
		if (source.Shared is T) return (T)Arm((ParticleEmitter)slot.CopyComponent(source.Shared), source, share);
		var emitter = slot.AttachComponent<T>();
		emitter.System.Target = source.Shared.System.Target;
		Arm(emitter, source, share);
		var color = colorX.White;
		foreach (var field in Colors(source.Shared)) {
			color = field.Value;
			break;
		}
		foreach (var field in Colors(emitter))
			field.Value = color;
		// Emit in random directions.
		if (emitter.GetSyncMember("RandomDirectionWeight") is Sync<float> random) random.Value = 1f;
		return emitter;
	}

	// With BurstOnStart each client fires the burst itself when the emitter starts there.
	private static ParticleEmitter Arm(ParticleEmitter emitter, LoadedEffect.Emitter source, float share) {
		emitter.Rate.Value = source.Rate * share;
		emitter.BurstOnActivatedMin.Value = source.BurstMin * share;
		emitter.BurstOnActivatedMax.Value = source.BurstMax * share;
		emitter.BurstOnStart.Value = true;
		return emitter;
	}

	// The emitter's color fields. A point emitter has one, a line two, a box eight and a sphere none.
	private static IEnumerable<Sync<colorX>> Colors(ParticleEmitter emitter) {
		foreach (string name in ColorFields) {
			if (emitter.GetSyncMember(name) is Sync<colorX> field) yield return field;
		}
	}

	private static Slot NodeOf(Slot inside) {
		var visual = inside.GetComponentInParents<ProtoFluxNodeVisual>();
		return visual?.Node.Target?.Slot ?? visual?.Slot ?? inside;
	}

	// Points along the wire's curve as the engine draws it, in global space, and the colors at its two ends.
	private static void Curve(ProtoFluxWireManager wire, Span<float3> points, out colorX start, out colorX end) {
		var strip = WireAtlas.Parts(wire).Strip;
		if (strip == null || strip.IsRemoved) {
			points.Fill(wire.Slot.GlobalPosition);
			start = end = colorX.White;
			return;
		}
		start = strip.Color0.Value;
		end = strip.Color1.Value;
		float3 p0 = strip.Point0.Value, p1 = strip.Point1.Value, t0 = strip.Tangent0.Value, t1 = strip.Tangent1.Value;
		float half = MathX.Distance(in p0, in p1) * 0.5f, exp = strip.Exp.Value;
		if (t0.Magnitude > half) t0 = t0.Normalized * half;
		if (t1.Magnitude > half) t1 = t1.Normalized * half;
		for (int i = 0; i <= WireSegments; i++) {
			float t = i / (float)WireSegments;
			float lerp = t < 0.5f ? MathX.Pow(t * 2f, exp) * 0.5f : 1f - (MathX.Pow(1f - ((t - 0.5f) * 2f), exp) * 0.5f);
			points[i] = strip.Slot.LocalPointToGlobal(MathX.LerpUnclamped(p0 + (t0 * t), p1 + (t1 * (1f - t)), lerp));
		}
	}
}
