using System.Runtime.CompilerServices;

namespace DotBrowser.Core.JavaScript;

/// <summary>
/// Immutable hidden-class (shape) node in a property transition tree.
/// Plain <see cref="JsObject"/> instances store simple data properties
/// (<c>Writable &amp;&amp; Enumerable &amp;&amp; Configurable &amp;&amp; !IsAccessor</c>)
/// in a dense <see cref="JsValue"/>[] indexed by the slots assigned by their shape,
/// up to <see cref="MaxFastProperties"/> properties.
/// </summary>
public sealed class JsShape
{
    /// <summary>
    /// Maximum number of own properties stored in fast-shape mode before a
    /// <see cref="JsObject"/> converts to dictionary mode.
    /// </summary>
    public const int MaxFastProperties = 64;

    private const int DictionaryThreshold = 12;
    private const int MinPruneThreshold = 32;

    private static int _nextShapeId = 1; // 0 is reserved for dictionary/subclass mode
    private static int _protoVersion = 1; // 0 is reserved for uninitialized IC entries

    /// <summary>
    /// Root shape representing an empty object with zero own properties (<c>ShapeId == 1</c>).
    /// </summary>
    public static readonly JsShape Empty = new(1, [], null);

    private readonly string[] _keys;
    private readonly Lock _transitionLock = new();
    private Dictionary<string, int>? _slotMap;

    // Compact single-child fast path; promoted to _transitions only when branching >= 2 live children.
    // All child references are weak so unreferenced shapes are reclaimed after navigation / GC.
    private string? _singleKey;
    private WeakReference<JsShape>? _singleTarget;
    private Dictionary<string, WeakReference<JsShape>>? _transitions;
    private int _addsSincePrune;

    private JsShape(int shapeId, string[] keys, JsShape? parent)
    {
        ShapeId = shapeId;
        _keys = keys;
        Parent = parent;
    }

    public int ShapeId { get; }

    public int SlotCount => _keys.Length;

    public IReadOnlyList<string> Keys => _keys;

    internal string[] RawKeys => _keys;

    internal JsShape? Parent { get; }

    public static int ProtoVersion => Volatile.Read(ref _protoVersion);

    public static void BumpProtoVersion() => Interlocked.Increment(ref _protoVersion);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetSlot(string key, out int slot)
    {
        var keys = _keys;
        if (keys.Length > DictionaryThreshold)
        {
            var map = Volatile.Read(ref _slotMap);
            if (map is null)
            {
                map = new Dictionary<string, int>(keys.Length, StringComparer.Ordinal);
                for (var i = 0; i < keys.Length; i++)
                {
                    map[keys[i]] = i;
                }

                Volatile.Write(ref _slotMap, map);
            }

            return map.TryGetValue(key, out slot);
        }

        for (var i = 0; i < keys.Length; i++)
        {
            if (string.Equals(keys[i], key, StringComparison.Ordinal))
            {
                slot = i;
                return true;
            }
        }

        slot = -1;
        return false;
    }

    private bool TryFindSlotNoAlloc(string key, out int slot)
    {
        var map = Volatile.Read(ref _slotMap);
        if (map is not null)
        {
            return map.TryGetValue(key, out slot);
        }

        var keys = _keys;
        for (var i = 0; i < keys.Length; i++)
        {
            if (string.Equals(keys[i], key, StringComparison.Ordinal))
            {
                slot = i;
                return true;
            }
        }

        slot = -1;
        return false;
    }

    public JsShape GetOrAddTransition(string key, out int slot)
    {
        if (TryFindSlotNoAlloc(key, out slot))
        {
            return this;
        }

        lock (_transitionLock)
        {
            var transitions = _transitions;
            if (transitions is not null)
            {
                if (transitions.TryGetValue(key, out var weak) && weak.TryGetTarget(out var live))
                {
                    slot = live._keys.Length - 1;
                    return live;
                }

                var newShape = CreateChild(key, out slot);
                transitions[key] = new WeakReference<JsShape>(newShape);

                var threshold = transitions.Count <= 256
                    ? MinPruneThreshold
                    : transitions.Count >> 1;
                if (++_addsSincePrune >= threshold)
                {
                    PruneDeadTransitions(transitions);
                    _addsSincePrune = 0;
                }

                return newShape;
            }

            var singleKey = _singleKey;
            var singleTarget = _singleTarget;
            if (singleKey is not null && singleTarget is not null && singleTarget.TryGetTarget(out var liveSingle))
            {
                if (string.Equals(singleKey, key, StringComparison.Ordinal))
                {
                    slot = liveSingle._keys.Length - 1;
                    return liveSingle;
                }

                var next = CreateChild(key, out slot);
                _transitions = new Dictionary<string, WeakReference<JsShape>>(StringComparer.Ordinal)
                {
                    [singleKey] = singleTarget,
                    [key] = new WeakReference<JsShape>(next),
                };
                _singleKey = null;
                _singleTarget = null;
                _addsSincePrune = 0;
                return next;
            }

            var first = CreateChild(key, out slot);
            _singleKey = key;
            _singleTarget = new WeakReference<JsShape>(first);
            return first;
        }
    }

    private JsShape CreateChild(string key, out int slot)
    {
        var newSlot = _keys.Length;
        var newKeys = new string[newSlot + 1];
        Array.Copy(_keys, newKeys, newSlot);
        newKeys[newSlot] = key;

        var nextId = Interlocked.Increment(ref _nextShapeId);
        slot = newSlot;
        return new JsShape(nextId, newKeys, this);
    }

    private static void PruneDeadTransitions(Dictionary<string, WeakReference<JsShape>> transitions)
    {
        List<string>? deadKeys = null;
        foreach (var kv in transitions)
        {
            if (!kv.Value.TryGetTarget(out _))
            {
                deadKeys ??= [];
                deadKeys.Add(kv.Key);
            }
        }

        if (deadKeys is not null)
        {
            for (var i = 0; i < deadKeys.Count; i++)
            {
                transitions.Remove(deadKeys[i]);
            }
        }
    }
}
