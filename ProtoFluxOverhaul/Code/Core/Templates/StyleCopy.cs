using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;

namespace ProtoFluxOverhaul;

// Copies the values of a template's components onto the matching components of a live visual.
internal static class StyleCopy {
	// Match the nth occurrence of the exact runtime type, using the slot's component order on both sides.
	internal static Component Match(Component source, Slot target) {
		var type = source.GetType();
		int occurrence = 0;
		foreach (var component in source.Slot.Components) {
			if (component == source) break;
			if (component.GetType() == type) occurrence++;
		}
		foreach (var component in target.Components) {
			if (component.GetType() == type && occurrence-- == 0) return component;
		}
		return null;
	}

	// Keep driven fields intact. Remap references to shared assets, matching siblings and the copied
	// subtree.
	internal static void Values(Component from, Component to, LoadedTemplate template, Func<Slot, string, bool> skip = null,
		Dictionary<IWorldElement, IWorldElement> clones = null) {
		// Components of one type list their members in the same order.
		bool same = from.GetType() == to.GetType();
		for (int i = 0; i < from.SyncMemberCount; i++) {
			if (!from.GetSyncMemberFieldInfo(i).IsPublic) continue;
			string name = same && skip == null ? null : from.GetSyncMemberName(i);
			if (skip?.Invoke(from.Slot, name) == true) continue;
			var source = from.GetSyncMember(i);
			var target = same ? to.GetSyncMember(i) : to.GetSyncMember(name);
			// Delegates aren't copied, so a button keeps the node's own press action.
			if (target == null || target.GetType() != source.GetType() || source is ISyncDelegate) continue;
			if (source is ISyncRef sourceRef) CopyReference(from, to, sourceRef, (ISyncRef)target, template, clones);
			else if (source is IField sourceField) CopyValue(sourceField, (IField)target);
			else if (source is ISyncList sourceList) CopyList(from, to, sourceList, (ISyncList)target, template, clones);
		}
	}

	private static void CopyValue(IField source, IField target) {
		if (target.IsDriven || Same(source, target)) return;
		StyleJournal.Write(target, source.BoxedValue);
	}

	// Most values already match. Comparing them through a typed delegate avoids boxing both.
	private static readonly ConcurrentDictionary<Type, Func<IField, IField, bool>> Comparers = new();
	private static readonly MethodInfo SameTypedMethod = typeof(StyleCopy).GetMethod(nameof(SameTyped), BindingFlags.NonPublic | BindingFlags.Static);

	private static bool Same(IField a, IField b) {
		var type = a.ValueType;
		if (type == null) return Equals(a.BoxedValue, b.BoxedValue);
		var same = Comparers.GetOrAdd(type, static fieldType => SameTypedMethod.MakeGenericMethod(fieldType).CreateDelegate<Func<IField, IField, bool>>());
		return same(a, b);
	}

	private static bool SameTyped<T>(IField a, IField b) =>
		a is IField<T> x && b is IField<T> y ? EqualityComparer<T>.Default.Equals(x.Value, y.Value) : Equals(a.BoxedValue, b.BoxedValue);

	private static void CopyReference(Component from, Component to, ISyncRef source, ISyncRef target, LoadedTemplate template,
		Dictionary<IWorldElement, IWorldElement> clones) {
		var original = source.Target;
		if (original == null || target.IsDriven) return;
		IWorldElement mapped = null;
		if (clones != null && clones.TryGetValue(original, out var inside)) {
			mapped = inside;
		} else if (original is IAssetProvider provider && LoadedTemplate.IsLocal(provider)) {
			// An asset the template didn't change equals the one the live visual already has. Keep that, don't clone it.
			if (target.Target is Worker current && Same((Worker)provider, current, 2)) return;
			mapped = template.Clone(provider);
		} else if (original is Component sibling && sibling.Slot == from.Slot) {
			mapped = sibling == from ? to : Match(sibling, to.Slot);
		} else if (original is ISyncMember { Parent: Component owner } member && owner.Slot == from.Slot) {
			var counterpart = owner == from ? to : Match(owner, to.Slot);
			// Wires can copy between mesh types with different member orders.
			if (counterpart != null && owner.GetSyncMemberName(member) is { } name) mapped = counterpart.GetSyncMember(name);
		}
		if (mapped == null || target.Target == mapped) return;
		if (target is ILinkRef && mapped is ILinkable { IsLinked: true }) return;
		StyleJournal.Write(target, mapped);
	}

	// Copies a list of references or values, such as a renderer's materials. The target grows to the template's length.
	private static void CopyList(Component from, Component to, ISyncList source, ISyncList target, LoadedTemplate template,
		Dictionary<IWorldElement, IWorldElement> clones) {
		if (source.ElementType != target.ElementType || target.IsDriven) return;
		while (target.Count < source.Count) StyleJournal.Grow(target);
		for (int i = 0; i < source.Count; i++) {
			var element = source.GetElement(i);
			var copy = target.GetElement(i);
			if (element is ISyncRef reference) CopyReference(from, to, reference, (ISyncRef)copy, template, clones);
			else if (element is IField field) CopyValue(field, (IField)copy);
		}
	}

	private static bool Same(Worker a, Worker b, int depth) {
		if (a.GetType() != b.GetType()) return false;
		for (int i = 0; i < a.SyncMemberCount; i++) {
			if (!a.GetSyncMemberFieldInfo(i).IsPublic) continue;
			var left = a.GetSyncMember(i);
			var right = b.GetSyncMember(i);
			if (left is ISyncRef leftRef) {
				var leftTarget = leftRef.Target;
				var rightTarget = ((ISyncRef)right).Target;
				if ((leftTarget == null) != (rightTarget == null)) return false;
				if (leftTarget is IAssetProvider && (depth == 0 || !Same((Worker)leftTarget, (Worker)rightTarget, depth - 1))) return false;
			} else if (left is IField leftField && !((IField)right).IsDriven && !Same(leftField, (IField)right)) {
				return false;
			}
		}
		return true;
	}
}

// Undo styling in place to preserve wires, grabs and selection. Restore only values that still match
// our last write so manual edits survive.
internal sealed class StyleJournal {
	[ThreadStatic] private static StyleJournal current;

	// Keyed by RefID. Hashing an engine object for the first time is slow, and every visual brings new objects.
	private readonly Dictionary<RefID, (IField Field, object Original, object Written)> fields = new();
	private readonly Dictionary<RefID, (ISyncRef Reference, IWorldElement Original, IWorldElement Written)> references = new();
	private readonly List<(ISyncList List, ISyncMember Member)> addedMembers = new();
	private readonly List<IDestroyable> added = new();

	// While the returned Recording is open, the static Write, Grow and Added record into this journal.
	internal Recording Record() {
		Prune();
		return new Recording(this);
	}

	// Stops recording until disposed. Undo destroys an added slot as a whole, so writes inside it need no record.
	internal static Recording Pause() => new(null);

	internal readonly struct Recording : IDisposable {
		private readonly StyleJournal previous;
		internal Recording(StyleJournal next) {
			previous = current;
			current = next;
		}
		public void Dispose() => current = previous;
	}

	internal static void Write(IField field, object value) {
		if (current != null) {
			ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(current.fields, field.ReferenceID, out bool known);
			entry = (field, known ? entry.Original : field.BoxedValue, value);
		}
		field.BoxedValue = value;
	}

	internal static void Write(ISyncRef reference, IWorldElement target) {
		if (current != null) {
			ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(current.references, reference.ReferenceID, out bool known);
			entry = (reference, known ? entry.Original : reference.Target, target);
		}
		reference.TrySet(target);
	}

	internal static void Grow(ISyncList list) {
		var member = list.AddElement();
		current?.addedMembers.Add((list, member));
	}

	internal static void Added(IDestroyable element) => current?.added.Add(element);

	// List elements are added and removed during a node's life, so entries for removed ones are dropped.
	private void Prune() {
		foreach (var (id, entry) in fields) if (entry.Field.IsRemoved) fields.Remove(id);
		foreach (var (id, entry) in references) if (entry.Reference.IsRemoved) references.Remove(id);
		addedMembers.RemoveAll(static entry => entry.List.IsRemoved || entry.Member.IsRemoved);
		added.RemoveAll(static element => element.IsDestroyed);
	}

	internal void Undo() {
		for (int i = added.Count - 1; i >= 0; i--) {
			if (!added[i].IsDestroyed) added[i].Destroy();
		}
		for (int i = addedMembers.Count - 1; i >= 0; i--) {
			var (list, member) = addedMembers[i];
			if (list.IsRemoved || list.IsDriven || member.IsRemoved || member.IsDriven) continue;
			int index = list.IndexOfElement(member);
			if (index >= 0) list.RemoveElement(index);
		}
		foreach (var (field, original, written) in fields.Values) {
			if (!field.IsRemoved && !field.IsDriven && Equals(field.BoxedValue, written)) field.BoxedValue = original;
		}
		foreach (var (reference, original, written) in references.Values) {
			if (reference.IsRemoved || reference.IsDriven || reference.Target != written) continue;
			if (original is { IsRemoved: false }) reference.TrySet(original);
			else reference.Clear();
		}
		added.Clear();
		addedMembers.Clear();
		fields.Clear();
		references.Clear();
	}
}

// Writes that skip driven fields and values that are already set, so an unchanged value isn't sent over the network.
internal static class FieldWrites {
	internal static void Assign<T>(this Sync<T> field, T value) {
		if (!field.IsDriven) field.Value = value;
	}

	internal static void Assign<T>(this SyncRef<T> field, T target) where T : class, IWorldElement {
		if (!field.IsDriven && field.Target != target) field.Target = target;
	}

	// Same as Assign, but recorded in the open StyleJournal so Undo can restore the value before the next template.
	internal static void AssignStyled<T>(this Sync<T> field, T value) {
		if (!field.IsDriven && !EqualityComparer<T>.Default.Equals(field.Value, value)) StyleJournal.Write(field, value);
	}
}
