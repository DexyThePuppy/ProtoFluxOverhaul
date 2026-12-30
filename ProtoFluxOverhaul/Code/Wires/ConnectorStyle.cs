using System.Reflection;

using FrooxEngine.UIX;

using Renderite.Shared;

namespace ProtoFluxOverhaul;

// The sixth atlas row keeps flow arrows pointing forward on mirrored outputs. Tube stubs still use the
// flat image for hit testing.
internal static class ConnectorStyle {
	private const int Rows = 6;
	// The engine's connector is this wide and as tall as its row.
	private const float Width = ProtoFluxNodeVisual.CONNECTOR_WIDTH;
	private const float RowHeight = ProtoFluxNodeVisual.ELEMENT_HEIGHT;
	// The engine's name for the slot that holds a connector's Image.
	private const string SlotName = "Connector";
	private static readonly ConditionalWeakTable<LoadedTemplate, SpriteProvider[,]> Sprites = new();
	private static readonly ConditionalWeakTable<Image, Original> Originals = new();

	private sealed class Original(Image image) {
		internal readonly IAssetProvider<Sprite> Sprite = image.Sprite.Target;
		internal readonly bool Flip = image.FlipHorizontally.Value, Preserve = image.PreserveAspect.Value;
		internal readonly float2 Min = image.RectTransform.AnchorMin.Value, Max = image.RectTransform.AnchorMax.Value;
		internal readonly float2 Lower = image.RectTransform.OffsetMin.Value, Upper = image.RectTransform.OffsetMax.Value;
		internal SpriteProvider Applied;
	}

	// The Connector Height setting: a connector's size as a share of the engine's.
	private static float Height => Math.Clamp(MathX.FilterInvalid(Config.GetValue(CONNECTOR_HEIGHT), 1f), 0.25f, 1f);

	// Read the actual connector height on saved or remote nodes. Row-spanning anchors use the row height,
	// fitted connectors use their offsets.
	internal static float HeightShare(RectTransform rect) {
		if (rect == null) return 1f;
		float share = rect.AnchorMax.Value.y - rect.AnchorMin.Value.y;
		if (share == 0f) share = (rect.OffsetMax.Value.y - rect.OffsetMin.Value.y) / RowHeight;
		return float.IsFinite(share) && share > 0f ? Math.Min(share, 1f) : 1f;
	}

	private static void Apply(Image connector) {
		var proxy = connector.Slot.GetComponent<ProtoFluxElementProxy>();
		if (proxy == null) return;
		var world = connector.World;
		var template = FavoriteTemplates.Get(world, TemplateKind.Connector);
		var rect = connector.RectTransform;
		bool styled = template?.ConnectorAtlas is { IsRemoved: false } && !connector.Sprite.IsDriven;
		float height = Height;
		Original original;
		if (styled || height != 1f || FavoriteTemplates.Get(world, TemplateKind.Node) != null) {
			original = Originals.GetValue(connector, static image => new Original(image));
			height = Fit(rect, proxy.IsOutput, height);
		} else {
			if (!Originals.Remove(connector, out original)) return;
			rect.AnchorMin.Assign(original.Min);
			rect.AnchorMax.Assign(original.Max);
			rect.OffsetMin.Assign(original.Lower);
			rect.OffsetMax.Assign(original.Upper);
		}
		if (!styled && original.Applied == null) return;
		var point = proxy.ConnectPoint.Target ?? proxy.Slot.FindChild(ProtoFluxNodeVisual.CONNECT_POINT_NAME);
		if (!styled) {
			ConnectorMesh.Find(point)?.Destroy();
			if (connector.Sprite.Target == original.Applied) {
				connector.Sprite.Assign(original.Sprite.FilterWorldElement());
				connector.PreserveAspect.Assign(original.Preserve);
				connector.FlipHorizontally.Assign(original.Flip);
			}
			original.Applied = null;
			return;
		}

		// A tube can hide the picture, but the tool still needs the flat image for hit testing.
		var tube = point == null ? null : ApplyTube(point, proxy, connector.Tint.Value, height, template);
		original.Applied = tube == null || template.ShowsConnectorPicture ? GetSprite(proxy, template) : GetClearSprite(world);
		connector.Sprite.Assign(original.Applied);
		connector.PreserveAspect.Assign(false);
		connector.FlipHorizontally.Assign(false);
	}

	// Keeps the connector's engine shape in a row of any height, since a template's taller rows would stretch it. It
	// stays against the node's edge, where its wire point is anchored. Returns the share of the engine's size it got.
	private static float Fit(RectTransform rect, bool output, float scale) {
		var (middle, tall) = GetRowPlacement(rect.Slot.Parent);
		float height = scale * tall / RowHeight;
		var side = new float2(output ? 1f : 0f, 0.5f);
		rect.AnchorMin.Assign(side);
		rect.AnchorMax.Assign(side);
		rect.OffsetMin.Assign(new float2(output ? -Width * height : 0f, middle - (RowHeight * height / 2f)));
		rect.OffsetMax.Assign(new float2(output ? 0f : Width * height, middle + (RowHeight * height / 2f)));
		return height;
	}

	// Align the connector to its label. Split labels can share a row without shrinking the ports. In taller
	// rows, cap the port at the stock size.
	private static (float Middle, float Tall) GetRowPlacement(Slot row) {
		float room = row.GetComponent<LayoutElement>()?.MinHeight.Value ?? RowHeight;
		if (!(room > 0f)) room = RowHeight;
		if (row.FindChild("Image")?.GetComponent<RectTransform>() is not { } label) return (0f, Math.Min(room, RowHeight));
		var (min, max) = (label.AnchorMin.Value.y, label.AnchorMax.Value.y);
		var (bottom, top) = (label.OffsetMin.Value.y, label.OffsetMax.Value.y);
		float tall = ((max - min) * room) + top - bottom;
		float middle = ((min + max - 1f) / 2f * room) + ((bottom + top) / 2f);
		if (!float.IsFinite(middle) || !(tall > 0f)) return (0f, Math.Min(room, RowHeight));
		if (room > RowHeight) return (middle, Math.Min(tall, RowHeight));
		bool halfRow = max - min <= 0.5f && (min >= 0.5f || max <= 0.5f);
		return (halfRow ? middle : 0f, room);
	}

	// Restyles the connectors of every node the local user built, after a favorite or Connector Height change. With
	// here set, only the nodes styled in this session.
	internal static void Restyle(World world, bool here = false) {
		if (!Config.GetValue(ENABLED)) return;
		if (here) {
			StyleTag.ForEachHere(world, Restyle);
			return;
		}
		foreach (var visual in world.RootSlot.GetComponentsInChildren<ProtoFluxNodeVisual>(Permissions.HasPermission))
			Restyle(visual.Slot);
	}

	private static void Restyle(Slot root) => Visit(root, style: true, clean: false);

	// Startup used to traverse the whole UI three times for saved drivers, connector images and wires.
	// Collect first: removing a leftover or fitting a tube can change the children of the slots we visit.
	private static void Visit(Slot root, bool style, bool clean) {
		var images = Pool.BorrowList<Image>();
		var wires = Pool.BorrowList<ProtoFluxWireManager>();
		var leftovers = Pool.BorrowList<Slot>();
		try {
			Collect(root);
			foreach (var slot in leftovers)
				if (!slot.IsRemoved) WireStyle.ClearLeftover(slot, style);
			foreach (var image in images)
				if (!image.IsRemoved) Apply(image);
			foreach (var wire in wires)
				if (!wire.IsRemoved) wire.MarkChangeDirty();
		} finally {
			Pool.Return(ref images);
			Pool.Return(ref wires);
			Pool.Return(ref leftovers);
		}

		void Collect(Slot slot) {
			if (clean && slot != root && WireStyle.IsStyleSlot(slot)) leftovers.Add(slot);
			if (style) {
				if (slot.Name == SlotName) slot.GetComponents(images);
				slot.GetComponents(wires);
			}
			for (int i = 0; i < slot.ChildrenCount; i++) Collect(slot[i]);
		}
	}

	private static int Row(ProtoFluxElementProxy proxy) => proxy switch {
		ProtoFluxImpulseProxy or ProtoFluxOperationProxy => proxy.IsOutput ? 5 : 4,
		ProtoFluxInputProxy or ProtoFluxOutputProxy => Math.Clamp(proxy.AtlasIndex, 0, 3),
		_ => 0
	};

	// Keep sprite rows with the pack. Switching packs must not retexture saved copies of a node.
	private static SpriteProvider GetSprite(ProtoFluxElementProxy proxy, LoadedTemplate template) {
		int row = Row(proxy);
		bool output = proxy.IsOutput;
		var sprites = Sprites.GetValue(template, static _ => new SpriteProvider[Rows, 2]);
		ref var sprite = ref sprites[row, output ? 1 : 0];
		if (sprite is { IsRemoved: false }) return sprite;
		sprite = template.SharedSlot().AttachComponent<SpriteProvider>();
		const float height = 1f / Rows;
		sprite.Rect.Value = new Rect(output ? 1f : 0f, (Rows - 1 - row) * height, output ? -1f : 1f, height);
		sprite.Texture.Target = template.ConnectorAtlas;
		return sprite;
	}

	// A sprite that draws nothing. Under a tube the connector's Image keeps its rect, because the tool points at it.
	private static SpriteProvider GetClearSprite(World world) {
		var texture = SharedAssets.GetShared<SolidColorTexture>(world, "PFO_Tex_Clear", "Materials", out bool apply);
		if (apply) texture.Color.Value = colorX.Clear;
		var sprite = SharedAssets.GetShared<SpriteProvider>(world, "PFO_Sprite_ClearQuad", "Sprites", out _);
		sprite.Texture.Assign(texture);
		return sprite;
	}

	// Set by FitTube and not copied from the template. Steps is among them, since a straight stub is two rings.
	private static readonly HashSet<string> TubeMembers = new(WireShape.EngineMembers) { "Steps" };

	// Builds or refits the stub on the connector's wire point, or removes it when the template has no tube. Returns the
	// stub, or null when there is none.
	private static TubeWireMesh ApplyTube(Slot point, ProtoFluxElementProxy proxy, colorX tint, float height, LoadedTemplate template) {
		var slot = ConnectorMesh.Find(point);
		var tube = slot?.GetComponent<TubeWireMesh>();
		if (template.ConnectorTube is not { IsRemoved: false } shape || template.ConnectorTubeMaterial is not { IsRemoved: false } material) {
			slot?.Destroy();
			return null;
		}
		if (tube == null) {
			slot = point.AddSlot(ConnectorMesh.SlotName);
			tube = slot.AttachComponent<TubeWireMesh>();
			slot.AttachMesh(tube, material);
		} else {
			// A saved stub may have lost its renderer or its material clone, and a new template brings another material.
			var renderer = slot.GetComponent<MeshRenderer>() ?? slot.AttachMesh(tube, material);
			renderer.Mesh.Assign(tube);
			renderer.Material.Assign(material);
		}
		StyleCopy.Values(shape, tube, template, static (_, name) => TubeMembers.Contains(name));
		FitTube(tube, proxy, tint, height);
		return tube;
	}

	// The stub runs from the node's edge into the node and is as wide and as tall as the flat connector. That is 16h
	// long and 32h across, in the canvas units the wire meshes use.
	private static void FitTube(TubeWireMesh tube, ProtoFluxElementProxy proxy, colorX tint, float height) {
		bool output = proxy.IsOutput;
		var inward = output ? float3.Left : float3.Right;
		float size = Width * height;
		tube.Steps.Assign(2);
		tube.Point0.Assign(float3.Zero);
		tube.Point1.Assign(inward * size);
		tube.Tangent0.Assign(float3.Zero);
		tube.Tangent1.Assign(float3.Zero);
		// The rings' up points at the viewer, the node's -Z side, so the first half of the way around is the visible
		// face. It runs from the top down on inputs and from the bottom up on outputs.
		var ring = floatQ.LookRotation(inward, float3.Backward);
		tube.Orientation0.Assign(ring);
		tube.Orientation1.Assign(ring);
		tube.Radius0.Assign(size);
		tube.Radius1.Assign(size);
		tube.Color0.Assign(tint);
		tube.Color1.Assign(tint);
		tube.Profile.Assign(ColorProfile.sRGB);
		// The stub is one radius long. Scale U by 2π to fill one cell, reversing the input band so the visible
		// side stays upright.
		int row = Row(proxy);
		float band = 1f / Rows;
		tube.UVScale.Assign(new float2(MathX.PI * 2f, output ? band : -band));
		tube.UVOffset.Assign(new float2(0f, (output ? Rows - 1 - row : Rows - row) * band));
	}

	// A node the local user built still has the connectors it was saved with, so it gets the current look when it's
	// loaded or spawned again. Drivers left by wires that went away while their styler was gone are cleared here too.
	[HarmonyPatch(typeof(ProtoFluxNodeVisual), "OnStart")]
	private static class SavedVisualPatch {
		private static void Postfix(ProtoFluxNodeVisual __instance) {
			if (!Config.GetValue(ENABLED)) return;
			try {
				Visit(__instance.Slot, Permissions.HasPermission(__instance), clean: true);
			} catch (Exception e) {
				Logger.Error("Failed to restyle a saved node's connectors", e);
			}
		}
	}

	// List elements that someone else adds to the local user's node are built on their client. This client only sees
	// the list change.
	[HarmonyPatch(typeof(ProtoFluxDynamicElementManager), "OnChanges")]
	private static class ListPatch {
		private static void Postfix(ProtoFluxDynamicElementManager __instance) {
			if (!Config.GetValue(ENABLED)) return;
			try {
				if (__instance.Visual.Target is { IsRemoved: false } visual && Permissions.HasPermission(visual)) Restyle(__instance.Slot);
			} catch (Exception e) {
				Logger.Error("Failed to style list connectors", e);
			}
		}
	}

	// Every connector is made by one of these methods, including list elements added after the node was built.
	[HarmonyPatch]
	private static class ElementPatch {
		private static MethodBase[] TargetMethods() => [
			AccessTools.Method(typeof(ProtoFluxNodeVisual), "GenerateInputElement"),
			AccessTools.Method(typeof(ProtoFluxNodeVisual), "GenerateOutputElement"),
			AccessTools.Method(typeof(ProtoFluxNodeVisual), "GenerateImpulseElement"),
			AccessTools.Method(typeof(ProtoFluxNodeVisual), "GenerateOperationElement")
		];

		private static void Postfix(ProtoFluxNodeVisual __instance, Slot __result) {
			if (!Config.GetValue(ENABLED)) return;
			try {
				var connector = __result.FindChild(SlotName)?.GetComponent<Image>();
				if (connector == null || !Permissions.HasPermission(__instance)) return;
				Apply(connector);
			} catch (Exception e) {
				Logger.Error("Failed to style node connector", e);
			}
		}
	}
}
