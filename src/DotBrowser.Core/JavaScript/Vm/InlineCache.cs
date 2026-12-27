using System.Runtime.CompilerServices;

namespace DotBrowser.Core.JavaScript.Vm;

/// <summary>
/// Compact 4-entry polymorphic inline cache (PIC) for property reads.
/// Stored inline as a value type inside <see cref="JsBytecodeChunk.GetCaches"/>:
/// 1 inline monomorphic entry plus a lazily allocated 3-entry overflow array
/// only when a site sees 2+ distinct shapes.
/// </summary>
public struct PropertyGetCache
{
    private struct PolyEntry
    {
        public int ShapeId;
        public int Slot;
        public int ProtoShapeId;
        public JsObject? ProtoHolder;
        public JsObject? DirectProto;
    }

    public string Key;

    public int ShapeId0;
    public int Slot0;
    public int ProtoShapeId0;
    public int ProtoVersion;
    public JsObject? ProtoHolder0;
    private JsObject? _directProto0;
    private PolyEntry[]? _poly;
    public bool Megamorphic;
    private byte _polyCount;

    public PropertyGetCache(string key)
    {
        Key = key;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGet(JsObject obj, out JsValue value)
    {
        var shapeId = obj.FastShapeId;
        if (shapeId != 0)
        {
            if (shapeId == ShapeId0)
            {
                var holder = ProtoHolder0;
                if (holder is null)
                {
                    value = obj.FastGetSlot(Slot0);
                    return true;
                }

                if (ProtoVersion == JsShape.ProtoVersion &&
                    ReferenceEquals(obj.Prototype, _directProto0) &&
                    holder.FastShapeId == ProtoShapeId0)
                {
                    value = holder.FastGetSlot(Slot0);
                    return true;
                }
            }
            else if (_poly is not null)
            {
                return TryGetPoly(obj, shapeId, out value);
            }
        }

        value = JsValue.Undefined;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryGetPoly(JsObject obj, int shapeId, out JsValue value)
    {
        var poly = _poly!;
        for (var i = 0; i < poly.Length; i++)
        {
            ref var entry = ref poly[i];
            if (entry.ShapeId == shapeId)
            {
                var holder = entry.ProtoHolder;
                if (holder is null)
                {
                    value = obj.FastGetSlot(entry.Slot);
                    return true;
                }

                if (ProtoVersion == JsShape.ProtoVersion &&
                    ReferenceEquals(obj.Prototype, entry.DirectProto) &&
                    holder.FastShapeId == entry.ProtoShapeId)
                {
                    value = holder.FastGetSlot(entry.Slot);
                    return true;
                }
            }
        }

        value = JsValue.Undefined;
        return false;
    }

    public void Update(JsObject obj, JsValue value)
    {
        if (Megamorphic)
        {
            return;
        }

        var shape = obj.FastShape;
        if (shape is null)
        {
            return;
        }

        if (shape.TryGetSlot(Key, out var ownSlot))
        {
            StoreEntry(shape.ShapeId, ownSlot, holder: null, directProto: null, protoShapeId: 0, protoVersion: 0);
            return;
        }

        var directProto = obj.Prototype;
        var curr = directProto;
        while (curr is not null)
        {
            if (curr is JsProxy)
            {
                return;
            }

            var pShape = curr.FastShape;
            if (pShape is not null)
            {
                if (pShape.TryGetSlot(Key, out var protoSlot))
                {
                    if (!curr.IsPrototypeObject)
                    {
                        curr.IsPrototypeObject = true;
                    }

                    StoreEntry(shape.ShapeId, protoSlot, curr, directProto, pShape.ShapeId, JsShape.ProtoVersion);
                    return;
                }
            }
            else if (curr.TryGetOwnDescriptor(Key, out _))
            {
                // Accessor or dictionary-mode data property — do not cache.
                return;
            }

            curr = curr.Prototype;
        }
    }

    private void StoreEntry(
        int shapeId,
        int slot,
        JsObject? holder,
        JsObject? directProto,
        int protoShapeId,
        int protoVersion)
    {
        if (holder is not null && ProtoVersion != 0 && ProtoVersion != protoVersion)
        {
            ClearProtoEntries();
        }

        if (holder is not null)
        {
            ProtoVersion = protoVersion;
        }

        // Update monomorphic entry in place if matching.
        if (ShapeId0 == shapeId && (holder is null ? ProtoHolder0 is null : ReferenceEquals(_directProto0, directProto)))
        {
            Slot0 = slot;
            ProtoHolder0 = holder;
            ProtoShapeId0 = protoShapeId;
            _directProto0 = directProto;
            return;
        }

        // Fill monomorphic slot if empty.
        if (ShapeId0 == 0)
        {
            ShapeId0 = shapeId;
            Slot0 = slot;
            ProtoHolder0 = holder;
            ProtoShapeId0 = protoShapeId;
            _directProto0 = directProto;
            return;
        }

        // Polymorphic overflow (up to 3 additional entries).
        var poly = _poly;
        if (poly is not null)
        {
            for (var i = 0; i < poly.Length; i++)
            {
                ref var e = ref poly[i];
                if (e.ShapeId == shapeId && (holder is null ? e.ProtoHolder is null : ReferenceEquals(e.DirectProto, directProto)))
                {
                    e.Slot = slot;
                    e.ProtoHolder = holder;
                    e.ProtoShapeId = protoShapeId;
                    e.DirectProto = directProto;
                    return;
                }
            }

            for (var i = 0; i < poly.Length; i++)
            {
                ref var e = ref poly[i];
                if (e.ShapeId == 0)
                {
                    e.ShapeId = shapeId;
                    e.Slot = slot;
                    e.ProtoHolder = holder;
                    e.ProtoShapeId = protoShapeId;
                    e.DirectProto = directProto;
                    _polyCount++;
                    return;
                }
            }

            // Exceeded 4 distinct shapes -> transition to megamorphic and release cached object references.
            Megamorphic = true;
            ShapeId0 = 0;
            Slot0 = 0;
            ProtoShapeId0 = 0;
            ProtoHolder0 = null;
            _directProto0 = null;
            _poly = null;
            _polyCount = 0;
            return;
        }

        poly = new PolyEntry[3];
        poly[0].ShapeId = shapeId;
        poly[0].Slot = slot;
        poly[0].ProtoHolder = holder;
        poly[0].ProtoShapeId = protoShapeId;
        poly[0].DirectProto = directProto;
        _poly = poly;
        _polyCount = 1;
    }

    private void ClearProtoEntries()
    {
        if (ProtoHolder0 is not null)
        {
            ShapeId0 = 0;
            Slot0 = 0;
            ProtoHolder0 = null;
            ProtoShapeId0 = 0;
            _directProto0 = null;
        }

        var poly = _poly;
        if (poly is not null)
        {
            for (var i = 0; i < poly.Length; i++)
            {
                if (poly[i].ProtoHolder is not null)
                {
                    poly[i] = default;
                    if (_polyCount > 0) _polyCount--;
                }
            }
        }
    }
}

/// <summary>
/// Compact 4-entry polymorphic inline cache (PIC) for property writes, supporting both
/// in-place slot overwrites and O(1) hidden-class transitions.
/// Stored inline as a value type inside <see cref="JsBytecodeChunk.SetCaches"/>.
/// </summary>
public struct PropertySetCache
{
    private struct PolyEntry
    {
        public int FromShapeId;
        public int Slot;
        public JsShape? ToShape;
    }

    public string Key;

    public int FromShapeId0;
    public int Slot0;
    public int ProtoVersion;
    public JsShape? ToShape0;
    private PolyEntry[]? _poly;
    public bool Megamorphic;
    private byte _polyCount;

    public PropertySetCache(string key)
    {
        Key = key;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TrySet(JsObject obj, JsValue value)
    {
        var shapeId = obj.FastShapeId;
        if (shapeId != 0)
        {
            if (shapeId == FromShapeId0)
            {
                var toShape = ToShape0;
                if (toShape is null)
                {
                    obj.FastSetSlot(Slot0, value);
                    return true;
                }

                if (ProtoVersion == JsShape.ProtoVersion)
                {
                    return obj.TryFastTransitionSet(toShape, Slot0, value);
                }
            }
            else if (_poly is not null)
            {
                return TrySetPoly(obj, shapeId, value);
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TrySetPoly(JsObject obj, int shapeId, JsValue value)
    {
        var poly = _poly!;
        for (var i = 0; i < poly.Length; i++)
        {
            ref var entry = ref poly[i];
            if (entry.FromShapeId == shapeId)
            {
                var toShape = entry.ToShape;
                if (toShape is null)
                {
                    obj.FastSetSlot(entry.Slot, value);
                    return true;
                }

                if (ProtoVersion == JsShape.ProtoVersion)
                {
                    return obj.TryFastTransitionSet(toShape, entry.Slot, value);
                }
            }
        }

        return false;
    }

    public void RecordOverwrite(int shapeId, int slot)
    {
        if (Megamorphic || shapeId == 0)
        {
            return;
        }

        StoreEntry(shapeId, slot, toShape: null, protoVersion: 0);
    }

    public void RecordTransition(int fromShapeId, JsShape toShape, int slot, int protoVersion)
    {
        if (Megamorphic || fromShapeId == 0 || toShape.SlotCount > JsShape.MaxFastProperties)
        {
            return;
        }

        StoreEntry(fromShapeId, slot, toShape, protoVersion);
    }

    private void StoreEntry(int fromShapeId, int slot, JsShape? toShape, int protoVersion)
    {
        if (toShape is not null && ProtoVersion != 0 && ProtoVersion != protoVersion)
        {
            ClearTransitionEntries();
        }

        if (toShape is not null)
        {
            ProtoVersion = protoVersion;
        }

        if (FromShapeId0 == fromShapeId)
        {
            Slot0 = slot;
            ToShape0 = toShape;
            return;
        }

        if (FromShapeId0 == 0)
        {
            FromShapeId0 = fromShapeId;
            Slot0 = slot;
            ToShape0 = toShape;
            return;
        }

        var poly = _poly;
        if (poly is not null)
        {
            for (var i = 0; i < poly.Length; i++)
            {
                ref var e = ref poly[i];
                if (e.FromShapeId == fromShapeId)
                {
                    e.Slot = slot;
                    e.ToShape = toShape;
                    return;
                }
            }

            for (var i = 0; i < poly.Length; i++)
            {
                ref var e = ref poly[i];
                if (e.FromShapeId == 0)
                {
                    e.FromShapeId = fromShapeId;
                    e.Slot = slot;
                    e.ToShape = toShape;
                    _polyCount++;
                    return;
                }
            }

            // Exceeded 4 distinct shapes -> transition to megamorphic and release cached JsShape references.
            Megamorphic = true;
            FromShapeId0 = 0;
            Slot0 = 0;
            ToShape0 = null;
            _poly = null;
            _polyCount = 0;
            return;
        }

        poly = new PolyEntry[3];
        poly[0].FromShapeId = fromShapeId;
        poly[0].Slot = slot;
        poly[0].ToShape = toShape;
        _poly = poly;
        _polyCount = 1;
    }

    private void ClearTransitionEntries()
    {
        if (ToShape0 is not null)
        {
            FromShapeId0 = 0;
            Slot0 = 0;
            ToShape0 = null;
        }

        var poly = _poly;
        if (poly is not null)
        {
            for (var i = 0; i < poly.Length; i++)
            {
                if (poly[i].ToShape is not null)
                {
                    poly[i] = default;
                    if (_polyCount > 0) _polyCount--;
                }
            }
        }
    }
}

/// <summary>
/// Monomorphic inline cache for global variable slot reads and writes.
/// Stored inline as a value type inside <see cref="JsBytecodeChunk.GlobalCaches"/>.
/// </summary>
public struct GlobalVarCache
{
    public string Name;
    public int GlobalShapeId;
    public int SlotIndex;
    public int CheckedEnvVersion;

    public GlobalVarCache(string name)
    {
        Name = name;
        GlobalShapeId = 0;
        SlotIndex = -1;
        CheckedEnvVersion = -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool TryGet(JsObject global, out JsValue value)
    {
        var shapeId = global.FastShapeId;
        if (shapeId != 0 && shapeId == GlobalShapeId)
        {
            value = global.FastGetSlot(SlotIndex);
            return true;
        }

        value = JsValue.Undefined;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool TrySet(JsObject global, JsValue value)
    {
        var shapeId = global.FastShapeId;
        if (shapeId != 0 && shapeId == GlobalShapeId)
        {
            global.FastSetSlot(SlotIndex, value);
            return true;
        }

        return false;
    }

    public void Update(JsObject global)
    {
        var shape = global.FastShape;
        if (shape is not null && shape.TryGetSlot(Name, out var slot))
        {
            GlobalShapeId = shape.ShapeId;
            SlotIndex = slot;
        }
        else
        {
            GlobalShapeId = 0;
            SlotIndex = -1;
        }
    }
}
