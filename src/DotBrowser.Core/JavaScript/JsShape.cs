using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace DotBrowser.Core.JavaScript;

/// <summary>
/// Immutable hidden-class (shape) node in a property transition tree.
/// Plain <see cref="JsObject"/> instances store simple data properties
/// (<c>Writable &amp;&amp; Enumerable &amp;&amp; Configurable &amp;&amp; !IsAccessor</c>)
/// in a dense <see cref="JsValue"/>[] indexed by the slots assigned by their shape.
/// </summary>
public sealed class JsShape
{
    private const int DictionaryThreshold = 8;

    private static int _nextShapeId = 1; // 0 is reserved for dictionary/subclass mode
    private static int _protoVersion = 1; // 0 is reserved for uninitialized IC entries

    /// <summary>
    /// Root shape representing an empty object with zero own properties (<c>ShapeId == 1</c>).
    /// </summary>
    public static readonly JsShape Empty = new(1, [], null);

    private readonly string[] _keys;
    private readonly Dictionary<string, int>? _slotMap;
    private readonly Lock _transitionLock = new();
    private ConcurrentDictionary<string, JsShape>? _transitions;

    private JsShape(int shapeId, string[] keys, JsShape? parent)
    {
        ShapeId = shapeId;
        _keys = keys;
        Parent = parent;

        if (keys.Length > DictionaryThreshold)
        {
            var map = new Dictionary<string, int>(keys.Length, StringComparer.Ordinal);
            for (var i = 0; i < keys.Length; i++)
            {
                map[keys[i]] = i;
            }

            _slotMap = map;
        }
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
        var map = _slotMap;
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
        var transitions = Volatile.Read(ref _transitions);
        if (transitions is not null && transitions.TryGetValue(key, out var cached))
        {
            slot = cached._keys.Length - 1;
            return cached;
        }

        if (TryGetSlot(key, out slot))
        {
            return this;
        }

        lock (_transitionLock)
        {
            transitions = _transitions;
            if (transitions is null)
            {
                transitions = new ConcurrentDictionary<string, JsShape>(StringComparer.Ordinal);
                Volatile.Write(ref _transitions, transitions);
            }
            else if (transitions.TryGetValue(key, out cached))
            {
                slot = cached._keys.Length - 1;
                return cached;
            }

            var newSlot = _keys.Length;
            var newKeys = new string[newSlot + 1];
            Array.Copy(_keys, newKeys, newSlot);
            newKeys[newSlot] = key;

            var nextId = Interlocked.Increment(ref _nextShapeId);
            var next = new JsShape(nextId, newKeys, this);
            transitions[key] = next;
            slot = newSlot;
            return next;
        }
    }
}
