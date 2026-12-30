using Elements.Assets;

using FrooxEngine.ProtoFlux.CoreNodes;
using FrooxEngine.UIX;

using Renderite.Shared;

namespace ProtoFluxOverhaul;

internal static class NodeTemplatePanels {
	// Whether a template panel is named after the node's exact type, or is shared with other types.
	internal enum PanelFit { Exact, Shared }

	private sealed class NodeNames {
		internal readonly string Exact, Bare, Group;

		internal NodeNames(Type type) {
			Exact = type.GetNiceName();
			Bare = type.GetBareName();
			Group = GroupName(type, Bare);
		}
	}

	// These group names are part of saved templates. A specialized panel takes precedence over its general group.
	private static string GroupName(Type node, string name) {
		if (typeof(ISource).IsAssignableFrom(node)) return "Sources";
		if (typeof(IDrive).IsAssignableFrom(node)) return "Drives";
		if (typeof(IDataModelStore).IsAssignableFrom(node)) return "Text Fields";
		var argument = node.IsGenericType ? node.GetGenericArguments()[0] : null;
		bool colorField = argument == typeof(color) || argument == typeof(colorX);
		return name switch {
			"LocalValue" or "LocalObject" or "StoredValue" or "StoredObject" or "ValueObjectInput" or "TypeObjectInput" => "Text Fields",
			"RefObjectInput" or "AssetInput" => "Reference Fields",
			"CallInput" or "AsyncCallInput" => "Call Buttons",
			"ImpulseDisplay" => "Impulse Displays",
			"ValueDisplay" when colorField => "Color Displays",
			"GenericValueDisplay" => "Generic Displays",
			"ValueDisplay" or "ObjectDisplay" => "Displays",
			"ValueInput" when argument == typeof(bool) || argument == typeof(bool2) || argument == typeof(bool3) || argument == typeof(bool4) => "Checkboxes",
			"ValueInput" when argument?.IsEnum == true => "Enum Fields",
			"ValueInput" when colorField => "Color Fields",
			"ValueInput" => "Value Fields",
			_ => null
		};
	}

	// Cache only immutable names. Edited templates still use their current slots and layout order.
	private static readonly ConditionalWeakTable<Type, NodeNames> Types = new();
	private static readonly ConditionalWeakTable<string, List<(string Name, string Generic)>> PanelLabels = new();

	private static NodeNames Names(Type type) => Types.GetValue(type, static t => new NodeNames(t));
	internal static string Title(Type type) => Names(type).Exact;

	// An ordinary node has at most one content panel. A saved template can have several.
	internal static Slot Content(Slot root) {
		if (root.FindChild(NodeStyle.Layout) is not { } layout) return null;
		Slot content = null;
		for (int i = 0; i < layout.ChildrenCount; i++) {
			var panel = layout[i];
			if (!IsPanel(panel)) continue;
			if (content != null) return null;
			content = panel;
		}
		return content;
	}

	// Panels share the node's Overlapping Layout with the two connector containers and the overview.
	private static bool IsPanel(Slot slot) => slot.Name is not (NodeStyle.Inputs or NodeStyle.Outputs or NodeStyle.OverviewName);
	internal static bool HasPanels(Slot visual) => visual.FindChild(NodeStyle.Layout)?.FindChild(IsPanel, 0) != null;

	// Match the exact type, generic type, then group. Panels may list comma-separated names. Layout order
	// breaks ties.
	internal static (Slot, PanelFit) FindSample(Slot source, Type type) {
		if (source.FindChild(NodeStyle.Layout) is not { } layout) return (null, PanelFit.Shared);
		var names = Names(type);
		Slot generic = null, grouped = null;
		for (int i = 0; i < layout.ChildrenCount; i++) {
			var panel = layout[i];
			if (!IsPanel(panel)) continue;
			foreach (var label in PanelLabels.GetValue(panel.Name ?? "", ParseNames)) {
				if (label.Name == names.Exact) return (panel, PanelFit.Exact);
				if (label.Generic == names.Bare) generic ??= panel;
				if (label.Name == names.Group) grouped ??= panel;
			}
		}
		return (generic ?? grouped, PanelFit.Shared);
	}

	// Commas inside angle brackets belong to a type, so "Foo<int, float>" is one name.
	private static List<(string, string)> ParseNames(string name) {
		var names = new List<(string, string)>();
		int depth = 0, start = 0;
		for (int i = 0; i <= name.Length; i++) {
			char c = i < name.Length ? name[i] : ',';
			if (c == '<') depth++;
			else if (c == '>') depth--;
			else if (c == ',' && depth <= 0) {
				string part = name[start..i].Trim();
				if (part.Length > 0) names.Add((part, OpenName(part)));
				start = i + 1;
			}
		}
		return names;
	}

	// Only bare names and placeholders match every type argument. A closed type needs an exact match.
	private static string OpenName(string name) {
		int open = name.IndexOf('<');
		if (open >= 0) {
			var arguments = name.AsSpan(open + 1).TrimEnd('>');
			foreach (var range in arguments.Split(',')) {
				var arg = MemoryExtensions.Trim(arguments[range]);
				if (arg.Length is 0 or > 2 || !char.IsUpper(arg[0])) return null;
			}
		}
		int end = name.AsSpan().IndexOfAny('`', '<');
		return end < 0 ? name : name[..end];
	}
}

// Type Color uses the connector color. Type Hue and Type Contrast give legible title colors. Prefer a
// template's ValueField, then an image or the button's normal tint.
internal static class TypeColor {
	private const string Color = "Type Color";
	private const string Hue = "Type Hue";
	private const string Contrast = "Type Contrast";

	// The highest luminance a Type Hue gets. Yellow and green at full strength would drown a white title.
	private const float Brightest = 0.3f;

	private static bool Named(Slot slot) => slot.Name is Color or Hue or Contrast;

	internal static bool LeftOut(Slot slot) => Named(slot) && !Config.GetValue(NODE_TYPE_COLORS);

	internal static void Apply(ProtoFluxNodeVisual visual, Text category) {
		// Finish the walk before changing or destroying any of the matching slots.
		List<Slot> slots = null;
		visual.Slot.ForeachChild(slot => {
			if (Named(slot)) (slots ??= new()).Add(slot);
		});
		var type = visual.Node.Target?.GetType();
		if (type == null || !Config.GetValue(NODE_TYPE_COLORS)) {
			if (slots != null)
				foreach (var slot in slots) slot.Destroy();
			return;
		}

		colorX color = type.GetTypeColor();
		category?.Color.AssignStyled(color);
		if (slots == null) return;
		foreach (var slot in slots) {
			colorX value = slot.Name switch { Hue => Strong(color), Contrast => Ink(color), _ => color };
			if (slot.GetComponent<ValueField<colorX>>() is { } field) field.Value.Assign(value);
			else if (slot.GetComponent<Image>() is { } image) image.Tint.Assign(value);
			else if (slot.Parent?.GetComponent<Button>() is { } button) Normal(button, value);
		}
	}

	// Only the driver of the button's own image is changed. The button's text keeps its colors.
	private static void Normal(Button button, colorX value) {
		var image = button.Slot.GetComponent<Image>();
		if (image == null) return;
		foreach (var driver in button.ColorDrivers) {
			if (driver.ColorDrive.Target == image.Tint) driver.NormalColor.AssignStyled(value);
		}
	}

	private static colorX Strong(colorX color) {
		var hue = new ColorHSV(ColorHSV.GetHue(color), 1f, 1f).ToRGB(ColorProfile.sRGB).ConvertProfile(ColorProfile.Linear);
		float brightness = hue.Luminance;
		if (brightness > Brightest) hue = hue.MulRGB(Brightest / brightness);
		return hue.ConvertProfile(ColorProfile.sRGB);
	}

	private static colorX Ink(colorX color) => color.Luminance > 0.5f ? colorX.Black : colorX.White;
}

// Pointing at a node's title bar shows the type's name instead of the title: "Multiplex" reads "ValueMultiplex<float>".
// Three stock components on the bar do it, so it works for everyone in the session, with or without the mod.
internal static class HoverTitle {
	private sealed class Entry(Text title, string name, HoverArea area, ValueCopy<bool> copy, BooleanValueDriver<string> driver) {
		internal void Restore() {
			if (area is { IsRemoved: false }) area.Destroy();
			if (!copy.IsRemoved) copy.Destroy();
			if (!driver.IsRemoved) driver.Destroy();
			// Removing a driver during hover leaves the type name on the title.
			if (!title.IsRemoved) title.Content.Assign(name);
		}
	}

	private static readonly ConditionalWeakTable<ProtoFluxNodeVisual, Entry> Installed = new();

	// Restyling can move the title to another slot.
	internal static void Apply(ProtoFluxNodeVisual visual) {
		Remove(visual);
		if (!Config.GetValue(ENABLED) || !Config.GetValue(TYPE_NAME_ON_TITLE_HOVER)) return;
		var title = NodeStyle.TitleText(visual.Slot);
		var type = visual.Node.Target?.GetType();
		if (title == null || type == null || title.Content.IsDriven) return;
		string name = title.Content.Value;
		string full = NodeTemplatePanels.Title(type);
		if (name == full) return;

		var bar = title.Slot.Parent;
		// The template's header may bring a HoverArea of its own. Only one attached here is removed again.
		var area = bar.GetComponentOrAttach<HoverArea>(out bool attached);
		var names = bar.AttachComponent<BooleanValueDriver<string>>();
		names.FalseValue.Value = name;
		// Type names are full of angle brackets, which the text would otherwise try to read as formatting tags.
		names.TrueValue.Value = StringParsingHelper.SanitizeFormatTags(full);
		names.TargetField.Target = title.Content;
		var copy = names.State.DriveFrom(area.IsHovering, searchForDuplicate: false);
		Installed.AddOrUpdate(visual, new(title, name, attached ? area : null, copy, names));
	}

	internal static void Remove(ProtoFluxNodeVisual visual) {
		if (Installed.Remove(visual, out var entry)) entry.Restore();
	}
}

// Clones the slots a template added to its node onto another node, with their components. ProtoFlux components,
// LocalMeshProvider and MissingComponent are left out (see Cloneable).
internal static class SlotCopy {
	// Clones the children the template has and the target lacks. A duplicated slot keeps its name, so a second "Text"
	// counts as added when the target has only one.
	internal static void Extras(Slot from, Slot to, LoadedTemplate template, Func<Slot, bool> skip = null, Action<Slot> added = null) {
		if (from == null || to == null) return;
		var seen = new KeyCounter<string>();
		for (int i = 0; i < from.ChildrenCount; i++) {
			var child = from[i];
			if (Match(child, to, seen) != null || TypeColor.LeftOut(child) || skip?.Invoke(child) == true || IsRenderRoot(child)) continue;
			var copy = Clone(child, to, template);
			added?.Invoke(copy);
		}
	}

	// Visit siblings in order so repeated names map to the same occurrence on both sides.
	private static Slot Match(Slot child, Slot target, KeyCounter<string> seen) {
		string name = child.Name ?? "";
		return ChildNamed(target, name, seen.Increment(name) - 1);
	}

	internal static Slot ChildNamed(Slot parent, ReadOnlySpan<char> name, int occurrence) {
		for (int i = 0; i < parent.ChildrenCount; i++) {
			var child = parent[i];
			if (name.SequenceEqual(child.Name) && occurrence-- == 0) return child;
		}
		return null;
	}

	internal static Slot Clone(Slot source, Slot parent, LoadedTemplate template) {
		var clones = Pool.BorrowDictionary<IWorldElement, IWorldElement>();
		var pairs = Pool.BorrowList<(Component, Component)>();
		try {
			// References to the slot the template added this to, and to the slots beside it, are mapped to the target's
			// own. A shadow can then copy the title it sits under.
			if (source.Parent != null) Beside(source.Parent, parent, source, clones);
			var slot = CloneSlot(source, parent, clones, pairs);
			StyleJournal.Added(slot);
			using (StyleJournal.Pause()) {
				// Components refer to each other, so values are copied once all of them exist.
				foreach (var (original, copy) in pairs)
					StyleCopy.Values(original, copy, template, null, clones);
			}
			return slot;
		} finally {
			Pool.Return(ref pairs);
			Pool.Return(ref clones);
		}
	}

	private static void Beside(Slot from, Slot to, Slot added, Dictionary<IWorldElement, IWorldElement> clones) {
		Map(from, to, clones);
		var seen = new KeyCounter<string>();
		for (int i = 0; i < from.ChildrenCount; i++) {
			var child = from[i];
			var match = Match(child, to, seen);
			if (child != added && match != null) Map(child, match, clones);
		}
	}

	private static void Map(Slot from, Slot to, Dictionary<IWorldElement, IWorldElement> clones) {
		clones[from] = to;
		foreach (var component in from.Components) {
			if (StyleCopy.Match(component, to) is { } own) Map(component, own, clones);
		}
	}

	private static void Map(Component from, Component to, Dictionary<IWorldElement, IWorldElement> clones) {
		clones[from] = to;
		for (int i = 0; i < from.SyncMemberCount; i++)
			clones[from.GetSyncMember(i)] = to.GetSyncMember(i);
	}

	// The canvas keeps the meshes it draws in a nameless slot of its own. That slot is never part of the look.
	private static bool IsRenderRoot(Slot slot) => slot.GetComponentInChildren<LocalMeshProvider>() != null;

	private static bool Cloneable(Type type) =>
		type.Namespace?.StartsWith("FrooxEngine.ProtoFlux", StringComparison.Ordinal) != true && type != typeof(LocalMeshProvider) && type != typeof(MissingComponent);

	private static Slot CloneSlot(Slot source, Slot parent, Dictionary<IWorldElement, IWorldElement> clones, List<(Component, Component)> pairs) {
		var slot = parent.AddSlot(source.Name ?? "");
		slot.ActiveSelf = source.ActiveSelf;
		slot.OrderOffset = source.OrderOffset;
		slot.LocalPosition = source.LocalPosition;
		slot.LocalRotation = source.LocalRotation;
		slot.LocalScale = source.LocalScale;
		clones[source] = slot;
		foreach (var component in source.Components) {
			var type = component.GetType();
			if (!Cloneable(type)) continue;
			// Attaching a component can add others to the slot. Those are reused instead of attached a second time.
			var copy = StyleCopy.Match(component, slot) ?? slot.AttachComponent(type);
			Map(component, copy, clones);
			pairs.Add((component, copy));
		}
		for (int i = 0; i < source.ChildrenCount; i++) CloneSlot(source[i], slot, clones, pairs);
		return slot;
	}
}
