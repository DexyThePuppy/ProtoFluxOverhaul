using Elements.Assets;

using FrooxEngine.UIX;

using PanelFit = ProtoFluxOverhaul.NodeTemplatePanels.PanelFit;

namespace ProtoFluxOverhaul;

// Copy UIX styling while keeping native controls and text. Wires owns connector sprites.
internal static class NodeStyle {
	// Slot names the engine gives the parts of a node visual.
	internal const string Layout = "Overlapping Layout";
	private const string ReferencesName = "References";
	internal const string Inputs = "Inputs & Operations";
	internal const string Outputs = "Outputs & Impulses";
	internal const string OverviewName = "Overview";
	private const string Connector = "Connector";

	// Inputs have their connectors on the left, outputs on the right. References holds neither connectors nor lists.
	private static readonly string[] Containers = [Inputs, Outputs];

	// Only visuals styled here follow favorite changes. Leave saved and remote visuals alone.
	private static readonly ConditionalWeakTable<ProtoFluxNodeVisual, StyleJournal> Styled = new();
	// List elements and rows without a label that are already styled, so a list change only styles the new elements.
	private static readonly ConditionalWeakTable<Slot, object> StyledElements = new();

	// Image#1 selects the second Image. Panel copies the look, and Extras includes decorative children.
	private sealed class Part(string[] path, Func<Slot, string, bool> skip = null, Type only = null, bool panel = false, bool extras = false) {
		internal readonly string[] Path = path;
		internal readonly Func<Slot, string, bool> Skip = skip;
		internal readonly Type Only = only;
		internal readonly bool Panel = panel;
		internal readonly bool Extras = extras;
	}

	private static readonly string[] Background = ["Image"];
	private static readonly string[] Header = ["Image#1"];
	private static readonly string[] Overview = [Layout, OverviewName];
	private static readonly string[] References = [ReferencesName];

	private static readonly Part HeaderPart = new(Header);

	private static readonly Part[] Parts = [
		// Only the VerticalLayout, for the containers' spacing and padding. The canvas size and fitting follow the node.
		new([], only: typeof(VerticalLayout)),
		new([Layout]),
		new([Layout, Inputs]),
		new([Layout, Outputs]),
		new(References),
		// The engine rewrites the background's Tint on every status change.
		new(Background, static (_, name) => name == "Tint"),
		HeaderPart,
		new(["Image#1", "Text"], static (_, name) => name == "Content"),
		// The engine drives the overview's color too. A slot the template added to the overview can cover it.
		new(Overview),
		new([Layout, OverviewName, "Text"], static (_, name) => name == "Content")
	];

	private static readonly Part FooterPart = new(null, static (_, name) => name == "Content");

	// Allow custom materials while preserving type color, orientation and wire size.
	private static readonly Part ConnectorPart = new([Connector],
		static (_, name) => name is "Tint" or "Sprite" or "FlipHorizontally" or "FlipVertically" || Placed(name));

	// Where the wire starts inside the connector. Only its position is copied. The engine puts it at the node's edge.
	private static readonly Part WirePointPart = new([Connector, ProtoFluxNodeVisual.CONNECT_POINT_NAME], static (_, name) => !Placed(name));

	private static readonly Part[] RowParts = [new([]), ConnectorPart, WirePointPart];
	private static readonly Part[] LabelParts = [
		new(["Image"], static (_, name) => name == "Tint"),
		new(["Image", "Text"], static (_, name) => name == "Content")
	];
	private static readonly Part[] ElementParts = [ConnectorPart, WirePointPart];

	// Preserve output list alignment and button-driven tints when mirroring inputs.
	private static readonly Part[] ListParts = [
		new([]),
		new(["Panel"], static (_, name) => Placed(name)),
		new(["Panel", "Horizontal Layout"], static (_, name) => name == "HorizontalAlign"),
		new(["Text"], static (_, name) => name is "Content" or "HorizontalAlign" || Placed(name)),
		new(["Image"], static (_, name) => Placed(name)),
		new(["Panel", "Horizontal Layout", "Button"], static (_, name) => name == "Tint", extras: true),
		new(["Panel", "Horizontal Layout", "Button", "Text"], static (_, name) => name == "Content"),
		new(["Panel", "Horizontal Layout", "Button#1"], static (_, name) => name == "Tint", extras: true),
		new(["Panel", "Horizontal Layout", "Button#1", "Text"], static (_, name) => name == "Content")
	];

	private static bool Placed(string name) => name is "AnchorMin" or "AnchorMax" or "OffsetMin" or "OffsetMax";

	// A panel keeps the text the node writes itself, including a display's NullContent placeholder.
	private static readonly Part PanelPart = new(null, static (_, name) => name is "Content" or "NullContent", panel: true);
	// A reference row, as Write has for its variable. The bar on its left keeps its Tint, the reference's type color.
	private static readonly Part ReferencePart = new(null,
		static (slot, name) => name is "Content" or "NullContent" || (name == "Tint" && slot.FindChild(ProtoFluxNodeVisual.CONNECT_POINT_NAME) != null), panel: true);
	// For a sample of another type. Its heights aren't copied, because Grow adds them on top of the node's own.
	private static readonly Part SharedPanelPart = new(null, static (_, name) => name is "Content" or "NullContent" or "MinHeight" or "PreferredHeight", panel: true);

	private const float RowHeight = ProtoFluxNodeVisual.ELEMENT_HEIGHT;

	// Node types already reported as having a panel no template panel covers.
	private static readonly HashSet<Type> Uncovered = new();

	private static readonly HashSet<Type> Look = new() {
		typeof(Image), typeof(RawImage), typeof(Text), typeof(RectTransform), typeof(LayoutElement), typeof(IgnoreLayout),
		typeof(HorizontalLayout), typeof(VerticalLayout), typeof(OverlappingLayout), typeof(GridLayout), typeof(Mask)
	};

	// Undo the old style in place so changing favorites keeps connections and selection.
	internal static void Restyle(World world) {
		if (!Config.GetValue(ENABLED)) return;
		LoadedTemplate template = null;
		bool requested = false;
		foreach (var (visual, journal) in Styled) {
			if (visual.World != world || visual.IsRemoved) continue;
			// Request once per world, and only if it has styled nodes.
			if (!requested) {
				template = FavoriteTemplates.Get(world, TemplateKind.Node);
				requested = true;
			}
			try {
				HoverTitle.Remove(visual);
				journal?.Undo();
				Style(visual, template, journal);
			} catch (Exception e) {
				Logger.Error("Failed to restyle a node", e);
			}
		}
	}

	internal static void RefreshTitles(World world) {
		foreach (var (visual, _) in Styled) {
			if (visual.World == world && !visual.IsRemoved) HoverTitle.Apply(visual);
		}
	}

	// The node's title. It's in the header, or in the spacer if the template gave a node without a header a title.
	internal static Text TitleText(Slot root) =>
		(Find(root, Header) ?? Spacer(root))?.FindChild("Text")?.GetComponent<Text>();

	private static void Style(ProtoFluxNodeVisual visual, LoadedTemplate template, StyleJournal journal = null) {
		var source = template?.NodeVisual.FilterWorldElement();
		if (journal == null) {
			if (source != null) journal = new StyleJournal();
			Styled.AddOrUpdate(visual, journal);
		}
		if (source != null) {
			using (journal.Record()) Apply(visual, template, source);
		}
		HoverTitle.Apply(visual);
	}

	private static void Apply(ProtoFluxNodeVisual visual, LoadedTemplate template, Slot source) {
		var root = visual.Slot;
		// A relay only takes the connectors' look. Its background gets the clear material and nothing else is copied.
		if (IsRelay(visual.Node.Target)) {
			if (Find(root, Background)?.GetComponent<Image>() is { Material: { IsDriven: false } material }) {
				var clear = Clear(root.World);
				if (material.Target != clear) StyleJournal.Write(material, clear);
			}
			StyleRows(source, root, template);
			return;
		}
		CopyParts(source, root, Parts, template);
		var footer = Footer(source);
		var targetFooter = Footer(root);
		var header = Find(source, Header);
		var targetHeader = Find(root, Header);
		var overview = Find(source, Overview);
		CopyPart(footer, targetFooter, FooterPart, template);
		if (targetHeader == null && header != null && Spacer(root) is { } spacer && BelowHeader(overview))
			Title(header, spacer, visual.Node.Target, template);
		StyleRows(source, root, template, includeLists: true);

		var content = NodeTemplatePanels.Content(root);
		var type = visual.Node.Target?.GetType();
		if (content != null && type != null) {
			var (panel, fit) = NodeTemplatePanels.FindSample(source, type);
			if (panel != null) CopyPanel(panel, content, fit, template, true, EditorParts(content));
			// Either a sample's name is misspelled, or a newer engine added this panel.
			else if (content.ChildrenCount > 0 && NodeTemplatePanels.HasPanels(source) && Uncovered.Add(type))
				Logger.Warn(NodeTemplatePanels.Title(type) + " has a panel no template panel covers.");
		}

		// Every reference row is styled from the template's first one, the way a panel of the exact type is.
		if (ReferenceRow(source) is { } reference && Find(root, References) is { } references) {
			foreach (var row in references.Children.Where(IsReferenceRow).ToList())
				CopyPanel(reference, row, PanelFit.Exact, template, true, EditorParts(row), ReferencePart);
		}

		var background = Find(source, Background);
		SlotCopy.Extras(background, Find(root, Background), template);
		SlotCopy.Extras(header, targetHeader, template);
		SlotCopy.Extras(overview, Find(root, Overview), template);
		// A text added to the footer can show the category with its own alignment and padding.
		SlotCopy.Extras(footer, targetFooter, template);
		// Nodes can omit a stock header, footer or spacer on purpose.
		SlotCopy.Extras(source, root, template, child => child == background || child == footer ||
			(child == header && header.FindChild("Text") != null) || child.Name is Layout or ReferencesName ||
			(child.Name == "Slot" && child.ChildrenCount == 0));
		TypeColor.Apply(visual, targetFooter?.GetComponent<Text>());
		SelectionTint.Apply(visual);
	}

	private static void StyleRows(Slot source, Slot root, LoadedTemplate template, bool includeLists = false) {
		var samples = new RowSamples(source);
		var layout = root.FindChild(Layout);
		var lists = new SlimList<Slot>();
		foreach (var side in Containers) {
			if (layout?.FindChild(side) is not { } rows) continue;
			var label = samples.Label(side);
			for (int i = 0; i < rows.ChildrenCount; i++) {
				var row = rows[i];
				if (IsList(row)) {
					if (includeLists) lists.Add(row);
					for (int j = 0; j < row.ChildrenCount; j++) {
						var element = row[j];
						if (element.FindChild(Connector) is { } port) StyleRow(samples.Get(side, IsFlow(port)), element, template, null);
					}
				} else if (row.FindChild(Connector) is { } connector) {
					StyleRow(samples.Get(side, IsFlow(connector)), row, template, row.FindChild("Image") != null ? label : null);
				}
			}
		}
		// Style the list controls after their rows. Either side can supply the sample.
		if (lists.Count == 0) return;
		var sample = source.FindChild(Layout);
		var list = sample?.FindChild(Inputs)?.FindChild(IsList, 0) ?? sample?.FindChild(Outputs)?.FindChild(IsList, 0);
		if (list != null) foreach (var target in lists) CopyParts(list, target, ListParts, template);
	}

	// Scan the template once. Prefer the same kind of connector, even if it has to be mirrored.
	private readonly struct RowSamples {
		private readonly Slot input, output, operation, impulse;

		internal RowSamples(Slot source) {
			var layout = source.FindChild(Layout);
			(input, operation) = First(layout?.FindChild(Inputs));
			(output, impulse) = First(layout?.FindChild(Outputs));
		}

		private static (Slot Value, Slot Flow) First(Slot container) {
			Slot value = null, flow = null;
			if (container == null) return default;
			for (int i = 0; i < container.ChildrenCount; i++) {
				var row = container[i];
				if (row.FindChild(Connector) is not { } connector || row.FindChild("Image") == null) continue;
				if (IsFlow(connector)) flow ??= row;
				else value ??= row;
				if (flow != null && value != null) break;
			}
			return (value, flow);
		}

		internal (Slot Row, bool Mirrored) Get(string side, bool flow) {
			var left = flow ? operation : input;
			var right = flow ? impulse : output;
			if (left == null && right == null) (left, right) = (input ?? operation, output ?? impulse);
			if (side == Outputs) (left, right) = (right, left);
			return (left ?? right, left == null);
		}

		internal (Slot Row, bool Mirrored) Label(string side) =>
			(input ?? operation) is { } left ? (left, side != Inputs) : (output ?? impulse, side != Outputs);
	}

	// Only headerless relays need special handling. Continuously changing relays have a header.
	private static bool IsRelay(ProtoFluxNode node) =>
		node is { SupressHeaderAndFooter: true } && node.GetType().GetBareName().EndsWith("Relay", StringComparison.Ordinal);

	// Keep a transparent hit target so hovering a relay still shows its reference arrow.
	private static UI_UnlitMaterial Clear(World world) {
		var material = SharedAssets.GetShared<UI_UnlitMaterial>(world, "PFO_Clear", "Materials", out bool apply);
		if (apply) {
			material.Tint.Value = colorX.Clear;
			material.AlphaClip.Value = true;
			material.ZWrite.Value = ZWrite.Off;
		}
		return material;
	}

	private static bool IsFlow(Slot connector) =>
		connector.GetComponent<ProtoFluxOperationProxy>() != null || connector.GetComponent<ProtoFluxImpulseProxy>() != null;

	// List elements have no label. A labeled row can still lack a matching label sample.
	private static void StyleRow((Slot Row, bool Mirrored) sample, Slot row, LoadedTemplate template, (Slot Row, bool Mirrored)? label) {
		if (sample.Row == null) return;
		CopyParts(sample.Row, row, label == null ? ElementParts : RowParts, template, sample.Mirrored);
		if (label == null) StyledElements.AddOrUpdate(row, null);
		if (label is not { Row: { } labelRow, Mirrored: var labelMirrored }) return;
		CopyParts(labelRow, row, LabelParts, template, labelMirrored);
		SlotCopy.Extras(labelRow.FindChild("Image"), row.FindChild("Image"), template, added: labelMirrored ? ReflectAll : null);
	}

	// Mirror row geometry on the opposite side. Keep text upright and preserve its vertical nudge.
	private static void Reflect(Slot slot) {
		var text = slot.GetComponent<Text>();
		if (slot.GetComponent<RectTransform>() is { } rect) {
			var (anchorMin, anchorMax) = (rect.AnchorMin.Value, rect.AnchorMax.Value);
			var (offsetMin, offsetMax) = (rect.OffsetMin.Value, rect.OffsetMax.Value);
			var pivot = rect.Pivot.Value;
			if (text == null) {
				rect.AnchorMin.AssignStyled(float2.One - anchorMax);
				rect.AnchorMax.AssignStyled(float2.One - anchorMin);
				rect.OffsetMin.AssignStyled(-offsetMax);
				rect.OffsetMax.AssignStyled(-offsetMin);
				rect.Pivot.AssignStyled(float2.One - pivot);
			} else {
				rect.AnchorMin.AssignStyled(new float2(1f - anchorMax.x, anchorMin.y));
				rect.AnchorMax.AssignStyled(new float2(1f - anchorMin.x, anchorMax.y));
				rect.OffsetMin.AssignStyled(new float2(-offsetMax.x, offsetMin.y));
				rect.OffsetMax.AssignStyled(new float2(-offsetMin.x, offsetMax.y));
				rect.Pivot.AssignStyled(new float2(1f - pivot.x, pivot.y));
			}
		}
		if (text != null) {
			text.HorizontalAlign.AssignStyled(text.HorizontalAlign.Value switch {
				TextHorizontalAlignment.Left => TextHorizontalAlignment.Right,
				TextHorizontalAlignment.Right => TextHorizontalAlignment.Left,
				var align => align
			});
		}
	}

	private static void ReflectAll(Slot slot) => slot.ForeachChild(Reflect, includeSelf: true);

	// Shared samples can contain controls for a different node type. Only exact matches can clone whole subtrees.
	private static void CopyPanel(Slot from, Slot to, PanelFit fit, LoadedTemplate template, bool outermost, HashSet<Slot> editorParts, Part part = null) {
		CopyPart(from, to, part ?? (fit == PanelFit.Exact ? PanelPart : SharedPanelPart), template);
		if (fit != PanelFit.Exact) Grow(from, to);
		// Copy visibility inside the panel. The sample itself is hidden and field editors manage their own buttons.
		if (!outermost && editorParts?.Contains(to) != true) to.ActiveSelf_Field.AssignStyled(from.ActiveSelf);
		if (from.ChildrenCount == 0) return;
		HashSet<Slot> used = null;
		if (to.ChildrenCount > 0) PairChildren(to, new KeyCounter<Slot>());
		for (int i = 0; i < from.ChildrenCount; i++) {
			var child = from[i];
			if (used?.Contains(child) != true && (fit == PanelFit.Exact || IsDecorativeSubtree(child)) && !TypeColor.LeftOut(child)) SlotCopy.Clone(child, to, template);
		}

		// Look through layout-only wrappers (quaternion axes). Each matrix row starts the turns over.
		void PairChildren(Slot parent, KeyCounter<Slot> handedOut) {
			foreach (var child in parent.Children.ToList()) {
				if (!child.IsPersistent) continue;
				var required = ControlTypes(child);
				if (MatchPanelChild(child, from, required, handedOut) is { } twin) {
					(used ??= new()).Add(twin);
					CopyPanel(twin, child, fit, template, false, editorParts, part);
				} else if (child.ChildrenCount > 0 && required.Count == 0 &&
					child.GetComponent<Image>() == null && child.GetComponent<RawImage>() == null && child.GetComponent<Text>() == null) {
					bool matrixRow = child.ChildrenCount > 1 && child.GetComponent<HorizontalLayout>() != null;
					PairChildren(child, matrixRow ? new KeyCounter<Slot>() : handedOut);
				}
			}
		}
	}

	// Slots a field editor keeps for itself, such as the clear button it shows only for text.
	private static HashSet<Slot> EditorParts(Slot panel) {
		HashSet<Slot> parts = null;
		panel.ForeachComponentInChildren<MemberEditor>(editor => {
			foreach (var member in editor.SyncMembers)
				if (member is ISyncRef { Target: var target } && (target as Slot ?? (target as Component)?.Slot) is { } slot) (parts ??= new()).Add(slot);
		});
		return parts;
	}

	// Prefer a complete match for the controls on this slot. Rotate equal candidates.
	private static Slot MatchPanelChild(Slot child, Slot parent, SlimList<Type> required, KeyCounter<Slot> handedOut) {
		var matches = new SlimList<Slot>();
		(bool Partial, int Difference) best = default;
		for (int i = 0; i < parent.ChildrenCount; i++) {
			var candidate = parent[i];
			if (candidate.Name != child.Name) continue;
			var offered = ControlTypes(candidate);
			bool partial = !Subset(required, offered);
			if (partial && (offered.Count == 0 || !Subset(offered, required))) continue;
			// Prefer a complete match. Within each tier, the closest count has the fewest extra or missing types.
			var rank = (Partial: partial, Difference: Math.Abs(offered.Count - required.Count));
			int comparison = matches.Count == 0 ? -1 : rank.CompareTo(best);
			if (comparison < 0) {
				best = rank;
				matches.Clear();
			}
			if (comparison <= 0) matches.Add(candidate);
		}
		if (matches.Count == 0) return null;
		int turn = handedOut.Increment(matches[0]) - 1;
		return matches[turn % matches.Count];

		static bool Subset(SlimList<Type> a, SlimList<Type> b) {
			foreach (var type in a) if (!b.Contains(type)) return false;
			return true;
		}
	}

	// What makes a slot work rather than look: Button, TextField, Checkbox and other interface components not in Look.
	private static SlimList<Type> ControlTypes(Slot slot) {
		var works = new SlimList<Type>();
		foreach (var component in slot.Components) {
			var type = component.GetType();
			if (type.Namespace != "FrooxEngine.UIX" || Look.Contains(type)) continue;
			if (type.IsGenericType) type = type.GetGenericTypeDefinition();
			if (!works.Contains(type)) works.Add(type);
		}
		return works;
	}

	// Keep extra rows in tall displays. A four-row matrix stays three rows taller than the sample.
	private static void Grow(Slot from, Slot to) {
		if (from.GetComponent<LayoutElement>() is not { } sample || to.GetComponent<LayoutElement>() is not { } own) return;
		Height(sample.MinHeight, own.MinHeight);
		Height(sample.PreferredHeight, own.PreferredHeight);
	}

	// A negative height is unset and leaves the panel to its layout, as on a color display. Those stay as they are.
	private static void Height(Sync<float> sample, Sync<float> own) {
		if (own.Value < 0f || sample.Value < 0f) return;
		float height = own.Value > RowHeight ? own.Value + sample.Value - RowHeight : sample.Value;
		own.AssignStyled(height);
	}

	private static bool IsDecorativeSubtree(Slot slot) => slot.ForeachComponentInChildren<Component>(static component => Look.Contains(component.GetType()) || component is IAssetProvider);

	// Use the spacer for a title when the overview leaves it visible.
	private static Slot Spacer(Slot root) =>
		root.FindChild(static child => child.Name == "Slot" && child.GetComponent<LayoutElement>() != null && child.GetComponent<Text>() == null, maxDepth: 0);

	private static bool BelowHeader(Slot overview) => overview?.GetComponent<RectTransform>() is { } rect && rect.OffsetMax.Value.y <= 0f;

	private static void Title(Slot header, Slot spacer, ProtoFluxNode node, LoadedTemplate template) {
		CopyPart(header, spacer, HeaderPart, template);
		// The title is cloned first, so the slots the template put beside it can refer to it.
		if (header.FindChild("Text") is { } title && spacer.FindChild("Text") == null && SlotCopy.Clone(title, spacer, template).GetComponent<Text>() is { } text)
			text.Content.Assign(GetSpacerTitle(node));
		SlotCopy.Extras(header, spacer, template);
	}

	// The overview already shows the symbol. Derive a title such as Add from ValueAdd<float>.
	private static string GetSpacerTitle(ProtoFluxNode node) {
		if (node == null) return "";
		string name = node.GetType().GetBareName().BeautifyName();
		if (name.Length > 6 && name.StartsWith("Value ", StringComparison.Ordinal)) return name[6..];
		if (name.Length > 7 && name.StartsWith("Object ", StringComparison.Ordinal)) return name[7..];
		return name;
	}

	private static Slot ReferenceRow(Slot visual) => Find(visual, References)?.FindChild(IsReferenceRow, maxDepth: 0);

	private static bool IsReferenceRow(Slot row) => row.FindChild("Header")?.FindChild(ProtoFluxNodeVisual.CONNECT_POINT_NAME) != null;

	private static bool IsList(Slot slot) => slot.FindChild("Panel")?.FindChild("Horizontal Layout") != null;

	// Follows a path of child names. This runs on every node build, so a step without '#' uses Slot.FindChild.
	private static Slot Find(Slot start, string[] path) {
		var slot = start;
		foreach (string step in path) {
			if (slot == null) return null;
			int hash = step.IndexOf('#');
			slot = hash < 0 ? slot.FindChild(step)
				: SlotCopy.ChildNamed(slot, step.AsSpan(0, hash), int.Parse(step.AsSpan(hash + 1)));
		}
		return slot;
	}

	// The engine puts the category path, a gray text, right after References.
	private static Slot Footer(Slot root) {
		bool after = false;
		for (int i = 0; i < root.ChildrenCount; i++) {
			var child = root[i];
			if (after && child.GetComponent<Text>() != null) return child;
			after |= child.Name == ReferencesName;
		}
		return null;
	}

	private static void CopyParts(Slot sample, Slot target, Part[] parts, LoadedTemplate template, bool mirrored = false) {
		foreach (var part in parts) {
			var from = Find(sample, part.Path);
			if (from == null || Find(target, part.Path) is not { } to) continue;
			CopyPart(from, to, part, template);
			if (mirrored && part != ConnectorPart) Reflect(to);
			if (part.Extras) SlotCopy.Extras(from, to, template);
		}
	}

	private static void CopyPart(Slot from, Slot to, Part part, LoadedTemplate template) {
		if (from == null || to == null || from.ComponentCount == 0) return;
		// Attach siblings before copying references. Record implicit additions too, such as a mask image.
		List<Component> before = null;
		if (part.Only == null) {
			foreach (var component in from.Components) {
				if (!Allowed(component.GetType(), part) || StyleCopy.Match(component, to) != null) continue;
				before ??= new List<Component>(to.Components);
				to.AttachComponent(component.GetType());
			}
			if (before != null)
				foreach (var component in to.Components)
					if (!before.Contains(component)) StyleJournal.Added(component);
		}
		// New components can fill holes earlier in the slot's component order.
		foreach (var component in from.Components) {
			var type = component.GetType();
			bool copy = part.Only != null ? type == part.Only : Allowed(type, part);
			if (!copy && component is not InteractionElement) continue;
			if (StyleCopy.Match(component, to) is not { } match) continue;
			if (copy) StyleCopy.Values(component, match, template, part.Skip);
			// A button drives its image and text. Style the driver, leaving its bindings intact.
			if (component is not InteractionElement source || match is not InteractionElement target) continue;
			target.BaseColor.AssignStyled(source.BaseColor.Value);
			for (int i = 0; i < Math.Min(source.ColorDrivers.Count, target.ColorDrivers.Count); i++) {
				var (a, b) = (source.ColorDrivers[i], target.ColorDrivers[i]);
				b.TintColorMode.AssignStyled(a.TintColorMode.Value);
				b.NormalColor.AssignStyled(a.NormalColor.Value);
				b.HighlightColor.AssignStyled(a.HighlightColor.Value);
				b.PressColor.AssignStyled(a.PressColor.Value);
				b.DisabledColor.AssignStyled(a.DisabledColor.Value);
			}
		}
	}

	// Keep native canvas sizing and reference shared assets instead of attaching them to each node.
	private static bool Allowed(Type type, Part part) => part.Panel ? Look.Contains(type)
		: type.Namespace == "FrooxEngine.UIX" && type != typeof(Canvas) && type != typeof(ContentSizeFitter) && !typeof(IAssetProvider).IsAssignableFrom(type);

	[HarmonyPatch(typeof(ProtoFluxNodeVisual), "BuildUI")]
	private static class BuildPatch {
		private static void Postfix(ProtoFluxNodeVisual __instance) {
			try {
				if (!Config.GetValue(ENABLED) || !Permissions.HasPermission(__instance)) return;
				CanvasOrder.Publish(__instance);
				Style(__instance, FavoriteTemplates.Get(__instance.World, TemplateKind.Node));
			} catch (Exception e) {
				Logger.Error("Failed to apply the node template", e);
			}
		}
	}

	// OnChanges sees newly built list elements and elements received from peers.
	[HarmonyPatch(typeof(ProtoFluxDynamicElementManager), "OnChanges")]
	private static class ListPatch {
		private static void Postfix(ProtoFluxDynamicElementManager __instance) {
			if (__instance.Visual.Target is { IsRemoved: false } visual) StyleElements(visual, __instance.Slot);
		}
	}

	private static void StyleElements(ProtoFluxNodeVisual visual, Slot list) {
		if (!Styled.TryGetValue(visual, out var journal) || journal == null || !Config.GetValue(ENABLED)) return;
		try {
			var added = new SlimList<(Slot Element, bool Flow)>();
			for (int i = 0; i < list.ChildrenCount; i++) {
				var element = list[i];
				if (!StyledElements.TryGetValue(element, out _) && element.FindChild(Connector) is { } connector) added.Add((element, IsFlow(connector)));
			}
			if (added.Count == 0) return;
			var template = FavoriteTemplates.Get(visual.World, TemplateKind.Node);
			var source = template?.NodeVisual.FilterWorldElement();
			var side = list.Parent?.Name;
			if (source == null || side is not (Inputs or Outputs)) return;
			var samples = new RowSamples(source);
			using (journal.Record()) {
				foreach (var (element, flow) in added) StyleRow(samples.Get(side, flow), element, template, null);
			}
		} catch (Exception e) {
			Logger.Error("Failed to style a list element", e);
		}
	}
}
