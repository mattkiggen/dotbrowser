using System.Runtime.CompilerServices;

namespace DotBrowser.Core.JavaScript.Vm;

/// <summary>
/// 4-entry polymorphic inline cache (PIC) for property reads.
/// Caches own fast-shape slots (zero prototype checks) and prototype-chain
/// fast-shape slots guarded by <see cref="JsShape.ProtoVersion"/> and the
/// receiver's direct prototype identity.
/// </summary>
public sealed class PropertyGetCache
{
    public string Key;

    public int ShapeId0;
    public int Slot0;
    public JsObject? ProtoHolder0;
    public int ProtoShapeId0;
    private JsObject? _directProto0;

    public int ShapeId1;
    public int Slot1;
    public JsObject? ProtoHolder1;
    public int ProtoShapeId1;
    private JsObject? _directProto1;

    public int ShapeId2;
    public int Slot2;
    public JsObject? ProtoHolder2;
    public int ProtoShapeId2;
    private JsObject? _directProto2;

    public int ShapeId3;
    public int Slot3;
    public JsObject? ProtoHolder3;
    public int ProtoShapeId3;
    private JsObject? _directProto3;

    public int ProtoVersion;
    public bool Megamorphic;
    private int _count;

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
            else if (shapeId == ShapeId1)
            {
                var holder = ProtoHolder1;
                if (holder is null)
                {
                    value = obj.FastGetSlot(Slot1);
                    return true;
                }

                if (ProtoVersion == JsShape.ProtoVersion &&
                    ReferenceEquals(obj.Prototype, _directProto1) &&
                    holder.FastShapeId == ProtoShapeId1)
                {
                    value = holder.FastGetSlot(Slot1);
                    return true;
                }
            }
            else if (shapeId == ShapeId2)
            {
                var holder = ProtoHolder2;
                if (holder is null)
                {
                    value = obj.FastGetSlot(Slot2);
                    return true;
                }

                if (ProtoVersion == JsShape.ProtoVersion &&
                    ReferenceEquals(obj.Prototype, _directProto2) &&
                    holder.FastShapeId == ProtoShapeId2)
                {
                    value = holder.FastGetSlot(Slot2);
                    return true;
                }
            }
            else if (shapeId == ShapeId3)
            {
                var holder = ProtoHolder3;
                if (holder is null)
                {
                    value = obj.FastGetSlot(Slot3);
                    return true;
                }

                if (ProtoVersion == JsShape.ProtoVersion &&
                    ReferenceEquals(obj.Prototype, _directProto3) &&
                    holder.FastShapeId == ProtoShapeId3)
                {
                    value = holder.FastGetSlot(Slot3);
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

        // Update matching entry in place if present.
        if (ShapeId0 == shapeId && (holder is null ? ProtoHolder0 is null : ReferenceEquals(_directProto0, directProto)))
        {
            Slot0 = slot;
            ProtoHolder0 = holder;
            ProtoShapeId0 = protoShapeId;
            _directProto0 = directProto;
            return;
        }

        if (ShapeId1 == shapeId && (holder is null ? ProtoHolder1 is null : ReferenceEquals(_directProto1, directProto)))
        {
            Slot1 = slot;
            ProtoHolder1 = holder;
            ProtoShapeId1 = protoShapeId;
            _directProto1 = directProto;
            return;
        }

        if (ShapeId2 == shapeId && (holder is null ? ProtoHolder2 is null : ReferenceEquals(_directProto2, directProto)))
        {
            Slot2 = slot;
            ProtoHolder2 = holder;
            ProtoShapeId2 = protoShapeId;
            _directProto2 = directProto;
            return;
        }

        if (ShapeId3 == shapeId && (holder is null ? ProtoHolder3 is null : ReferenceEquals(_directProto3, directProto)))
        {
            Slot3 = slot;
            ProtoHolder3 = holder;
            ProtoShapeId3 = protoShapeId;
            _directProto3 = directProto;
            return;
        }

        // Fill next empty slot (0..3).
        if (ShapeId0 == 0)
        {
            ShapeId0 = shapeId;
            Slot0 = slot;
            ProtoHolder0 = holder;
            ProtoShapeId0 = protoShapeId;
            _directProto0 = directProto;
            _count++;
            return;
        }

        if (ShapeId1 == 0)
        {
            ShapeId1 = shapeId;
            Slot1 = slot;
            ProtoHolder1 = holder;
            ProtoShapeId1 = protoShapeId;
            _directProto1 = directProto;
            _count++;
            return;
        }

        if (ShapeId2 == 0)
        {
            ShapeId2 = shapeId;
            Slot2 = slot;
            ProtoHolder2 = holder;
            ProtoShapeId2 = protoShapeId;
            _directProto2 = directProto;
            _count++;
            return;
        }

        if (ShapeId3 == 0)
        {
            ShapeId3 = shapeId;
            Slot3 = slot;
            ProtoHolder3 = holder;
            ProtoShapeId3 = protoShapeId;
            _directProto3 = directProto;
            _count++;
            return;
        }

        if (_count >= 4)
        {
            Megamorphic = true;
        }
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
            _count--;
        }

        if (ProtoHolder1 is not null)
        {
            ShapeId1 = 0;
            Slot1 = 0;
            ProtoHolder1 = null;
            ProtoShapeId1 = 0;
            _directProto1 = null;
            _count--;
        }

        if (ProtoHolder2 is not null)
        {
            ShapeId2 = 0;
            Slot2 = 0;
            ProtoHolder2 = null;
            ProtoShapeId2 = 0;
            _directProto2 = null;
            _count--;
        }

        if (ProtoHolder3 is not null)
        {
            ShapeId3 = 0;
            Slot3 = 0;
            ProtoHolder3 = null;
            ProtoShapeId3 = 0;
            _directProto3 = null;
            _count--;
        }
    }
}

/// <summary>
/// 4-entry polymorphic inline cache (PIC) for property writes, supporting both
/// in-place slot overwrites and O(1) hidden-class transitions.
/// </summary>
public sealed class PropertySetCache
{
    public string Key;

    public int FromShapeId0;
    public int Slot0;
    public JsShape? ToShape0;

    public int FromShapeId1;
    public int Slot1;
    public JsShape? ToShape1;

    public int FromShapeId2;
    public int Slot2;
    public JsShape? ToShape2;

    public int FromShapeId3;
    public int Slot3;
    public JsShape? ToShape3;

    public int ProtoVersion;
    public bool Megamorphic;
    private int _count;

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
            else if (shapeId == FromShapeId1)
            {
                var toShape = ToShape1;
                if (toShape is null)
                {
                    obj.FastSetSlot(Slot1, value);
                    return true;
                }

                if (ProtoVersion == JsShape.ProtoVersion)
                {
                    return obj.TryFastTransitionSet(toShape, Slot1, value);
                }
            }
            else if (shapeId == FromShapeId2)
            {
                var toShape = ToShape2;
                if (toShape is null)
                {
                    obj.FastSetSlot(Slot2, value);
                    return true;
                }

                if (ProtoVersion == JsShape.ProtoVersion)
                {
                    return obj.TryFastTransitionSet(toShape, Slot2, value);
                }
            }
            else if (shapeId == FromShapeId3)
            {
                var toShape = ToShape3;
                if (toShape is null)
                {
                    obj.FastSetSlot(Slot3, value);
                    return true;
                }

                if (ProtoVersion == JsShape.ProtoVersion)
                {
                    return obj.TryFastTransitionSet(toShape, Slot3, value);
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
        if (Megamorphic || fromShapeId == 0)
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

        if (FromShapeId1 == fromShapeId)
        {
            Slot1 = slot;
            ToShape1 = toShape;
            return;
        }

        if (FromShapeId2 == fromShapeId)
        {
            Slot2 = slot;
            ToShape2 = toShape;
            return;
        }

        if (FromShapeId3 == fromShapeId)
        {
            Slot3 = slot;
            ToShape3 = toShape;
            return;
        }

        if (FromShapeId0 == 0)
        {
            FromShapeId0 = fromShapeId;
            Slot0 = slot;
            ToShape0 = toShape;
            _count++;
            return;
        }

        if (FromShapeId1 == 0)
        {
            FromShapeId1 = fromShapeId;
            Slot1 = slot;
            ToShape1 = toShape;
            _count++;
            return;
        }

        if (FromShapeId2 == 0)
        {
            FromShapeId2 = fromShapeId;
            Slot2 = slot;
            ToShape2 = toShape;
            _count++;
            return;
        }

        if (FromShapeId3 == 0)
        {
            FromShapeId3 = fromShapeId;
            Slot3 = slot;
            ToShape3 = toShape;
            _count++;
            return;
        }

        if (_count >= 4)
        {
            Megamorphic = true;
        }
    }

    private void ClearTransitionEntries()
    {
        if (ToShape0 is not null)
        {
            FromShapeId0 = 0;
            Slot0 = 0;
            ToShape0 = null;
            _count--;
        }

        if (ToShape1 is not null)
        {
            FromShapeId1 = 0;
            Slot1 = 0;
            ToShape1 = null;
            _count--;
        }

        if (ToShape2 is not null)
        {
            FromShapeId2 = 0;
            Slot2 = 0;
            ToShape2 = null;
            _count--;
        }

        if (ToShape3 is not null)
        {
            FromShapeId3 = 0;
            Slot3 = 0;
            ToShape3 = null;
            _count--;
        }
    }
}

/// <summary>
/// Monomorphic inline cache for global variable slot reads and writes.
/// </summary>
public sealed class GlobalVarCache
{
    public string Name;
    public int GlobalShapeId;
    public int SlotIndex;

    public GlobalVarCache(string name)
    {
        Name = name;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGet(JsObject global, out JsValue value)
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
    public bool TrySet(JsObject global, JsValue value)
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
