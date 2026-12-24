using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace MogDub.Core;

internal sealed unsafe class DynamicTranslationCache : IDisposable
{
    public const int PositiveCapacity = 1024;
    public const int NegativeCapacity = 2048;
    public const int NegativeMaxEntryBytes = 2048;
    public const int NegativeMaxTotalBytes = 512 * 1024;

    private sealed class PositiveEntry
    {
        public readonly ulong Hash;
        public readonly byte[] KeyBytes;
        public readonly nint AllocationPtr;
        public readonly byte* ValPtr;
        public readonly int ValLen;

        public PositiveEntry(ulong hash, byte[] keyBytes, nint allocationPtr, byte* valPtr, int valLen)
        {
            this.Hash = hash;
            this.KeyBytes = keyBytes;
            this.AllocationPtr = allocationPtr;
            this.ValPtr = valPtr;
            this.ValLen = valLen;
        }
    }

    private sealed class NegativeEntry
    {
        public readonly ulong Hash;
        public readonly byte[] KeyBytes;

        public NegativeEntry(ulong hash, byte[] keyBytes)
        {
            this.Hash = hash;
            this.KeyBytes = keyBytes;
        }
    }

    private readonly Action<nint>? enqueueDeferredFree;
    private readonly Lock cacheLock = new();
    private readonly LinkedList<PositiveEntry> rawPositiveLru = new();
    private readonly Dictionary<ulong, List<LinkedListNode<PositiveEntry>>> rawPositiveIndex = new();
    private readonly LinkedList<PositiveEntry> idSafePositiveLru = new();
    private readonly Dictionary<ulong, List<LinkedListNode<PositiveEntry>>> idSafePositiveIndex = new();
    private readonly LinkedList<NegativeEntry> negativeLru = new();
    private readonly Dictionary<ulong, List<LinkedListNode<NegativeEntry>>> negativeIndex = new();
    private int negativeTotalBytes;
    private long estimatedMemoryBytes;
    private int disposed;

    public DynamicTranslationCache(Action<nint>? enqueueDeferredFree)
    {
        this.enqueueDeferredFree = enqueueDeferredFree;
    }

    public long EstimatedMemoryBytes => Volatile.Read(ref this.estimatedMemoryBytes);

    public bool TryLookupRaw(
        ulong hash,
        ReadOnlySpan<byte> keyUtf8,
        out bool positiveHit,
        out byte* translatedPtr,
        out int translatedByteLen)
    {
        return this.TryLookup(
            this.rawPositiveLru,
            this.rawPositiveIndex,
            hash,
            keyUtf8,
            hash,
            keyUtf8,
            out positiveHit,
            out translatedPtr,
            out translatedByteLen);
    }

    public bool TryLookupIdSafe(
        ulong fullHash,
        ReadOnlySpan<byte> fullKeyUtf8,
        ulong visibleHash,
        ReadOnlySpan<byte> visibleKeyUtf8,
        out bool positiveHit,
        out byte* translatedPtr,
        out int translatedByteLen)
    {
        return this.TryLookup(
            this.idSafePositiveLru,
            this.idSafePositiveIndex,
            fullHash,
            fullKeyUtf8,
            visibleHash,
            visibleKeyUtf8,
            out positiveHit,
            out translatedPtr,
            out translatedByteLen);
    }

    public bool TryLookupIdSafePositiveOnly(
        ulong fullHash,
        ReadOnlySpan<byte> fullKeyUtf8,
        out byte* translatedPtr,
        out int translatedByteLen)
    {
        lock (this.cacheLock)
        {
            if (Volatile.Read(ref this.disposed) != 0)
            {
                translatedPtr = null;
                translatedByteLen = 0;
                return false;
            }

            return TryLookupPositiveLruLocked(
                this.idSafePositiveLru,
                this.idSafePositiveIndex,
                fullHash,
                fullKeyUtf8,
                out translatedPtr,
                out translatedByteLen);
        }
    }

    public bool StoreRawPositive(
        ulong hash,
        ReadOnlySpan<byte> keyUtf8,
        byte[] translatedUtf8,
        out byte* valPtr,
        out int valLen)
    {
        return this.StorePositive(
            this.rawPositiveLru,
            this.rawPositiveIndex,
            hash,
            keyUtf8,
            translatedUtf8,
            out valPtr,
            out valLen);
    }

    public bool StoreIdSafePositive(
        ulong hash,
        ReadOnlySpan<byte> keyUtf8,
        byte[] translatedUtf8,
        out byte* valPtr,
        out int valLen)
    {
        return this.StorePositive(
            this.idSafePositiveLru,
            this.idSafePositiveIndex,
            hash,
            keyUtf8,
            translatedUtf8,
            out valPtr,
            out valLen);
    }

    public void RecordNegative(ulong hash, ReadOnlySpan<byte> keyUtf8)
    {
        if (keyUtf8.Length > NegativeMaxEntryBytes)
        {
            return;
        }

        var keyCopy = keyUtf8.ToArray();
        lock (this.cacheLock)
        {
            if (Volatile.Read(ref this.disposed) != 0)
            {
                return;
            }

            if (this.IsInNegativeLruLocked(hash, keyCopy))
            {
                return;
            }

            long deltaBytes = 0;
            while ((this.negativeLru.Count >= NegativeCapacity ||
                    this.negativeTotalBytes + keyCopy.Length > NegativeMaxTotalBytes) &&
                   this.negativeLru.Last is { } tail)
            {
                this.negativeLru.RemoveLast();
                RemoveFromBucket(this.negativeIndex, tail.Value.Hash, tail);
                this.negativeTotalBytes -= tail.Value.KeyBytes.Length;
                deltaBytes -= tail.Value.KeyBytes.Length + 48L;
            }

            var newNode = new LinkedListNode<NegativeEntry>(new NegativeEntry(hash, keyCopy));
            this.negativeLru.AddFirst(newNode);
            AddToBucket(this.negativeIndex, hash, newNode);
            this.negativeTotalBytes += keyCopy.Length;
            deltaBytes += keyCopy.Length + 48L;
            if (deltaBytes != 0)
            {
                Interlocked.Add(ref this.estimatedMemoryBytes, deltaBytes);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0)
        {
            return;
        }

        lock (this.cacheLock)
        {
            for (var node = this.rawPositiveLru.First; node != null; node = node.Next)
            {
                if (node.Value.AllocationPtr != 0)
                {
                    Marshal.FreeHGlobal(node.Value.AllocationPtr);
                }
            }

            this.rawPositiveLru.Clear();
            this.rawPositiveIndex.Clear();

            for (var node = this.idSafePositiveLru.First; node != null; node = node.Next)
            {
                if (node.Value.AllocationPtr != 0)
                {
                    Marshal.FreeHGlobal(node.Value.AllocationPtr);
                }
            }

            this.idSafePositiveLru.Clear();
            this.idSafePositiveIndex.Clear();

            this.negativeLru.Clear();
            this.negativeIndex.Clear();
            this.negativeTotalBytes = 0;
        }

        Interlocked.Exchange(ref this.estimatedMemoryBytes, 0);
    }

    private bool TryLookup(
        LinkedList<PositiveEntry> positiveLru,
        Dictionary<ulong, List<LinkedListNode<PositiveEntry>>> positiveIndex,
        ulong positiveHash,
        ReadOnlySpan<byte> positiveKeyUtf8,
        ulong negativeHash,
        ReadOnlySpan<byte> negativeKeyUtf8,
        out bool positiveHit,
        out byte* translatedPtr,
        out int translatedByteLen)
    {
        lock (this.cacheLock)
        {
            if (Volatile.Read(ref this.disposed) != 0)
            {
                positiveHit = false;
                translatedPtr = null;
                translatedByteLen = 0;
                return true;
            }

            if (TryLookupPositiveLruLocked(
                    positiveLru,
                    positiveIndex,
                    positiveHash,
                    positiveKeyUtf8,
                    out translatedPtr,
                    out translatedByteLen))
            {
                positiveHit = true;
                return true;
            }

            if (this.IsInNegativeLruLocked(negativeHash, negativeKeyUtf8))
            {
                positiveHit = false;
                translatedPtr = null;
                translatedByteLen = 0;
                return true;
            }
        }

        positiveHit = false;
        translatedPtr = null;
        translatedByteLen = 0;
        return false;
    }

    private bool StorePositive(
        LinkedList<PositiveEntry> lru,
        Dictionary<ulong, List<LinkedListNode<PositiveEntry>>> index,
        ulong hash,
        ReadOnlySpan<byte> keyUtf8,
        byte[] translatedUtf8,
        out byte* valPtr,
        out int valLen)
    {
        var keyCopy = keyUtf8.ToArray();
        nint evictedPtr = 0;

        lock (this.cacheLock)
        {
            if (Volatile.Read(ref this.disposed) != 0)
            {
                valPtr = null;
                valLen = 0;
                return false;
            }

            if (TryLookupPositiveLruLocked(lru, index, hash, keyCopy, out valPtr, out valLen))
            {
                return true;
            }

            var allocBytes = translatedUtf8.Length + 1;
            var allocPtr = Marshal.AllocHGlobal(allocBytes);
            var rawPtr = (byte*)allocPtr;
            WriteNullTerminated(translatedUtf8, rawPtr);

            long deltaBytes = (long)allocBytes + keyCopy.Length + 64L;
            if (lru.Count >= PositiveCapacity && lru.Last is { } tail)
            {
                lru.RemoveLast();
                RemoveFromBucket(index, tail.Value.Hash, tail);
                evictedPtr = tail.Value.AllocationPtr;
                deltaBytes -= (long)(tail.Value.ValLen + 1) + tail.Value.KeyBytes.Length + 64L;
            }

            var entry = new PositiveEntry(hash, keyCopy, allocPtr, rawPtr, translatedUtf8.Length);
            var node = new LinkedListNode<PositiveEntry>(entry);
            lru.AddFirst(node);
            AddToBucket(index, hash, node);
            if (deltaBytes != 0)
            {
                Interlocked.Add(ref this.estimatedMemoryBytes, deltaBytes);
            }

            valPtr = rawPtr;
            valLen = translatedUtf8.Length;
        }

        if (evictedPtr != 0)
        {
            this.ScheduleOrFreeNativePointer(evictedPtr);
        }

        return true;
    }

    private static bool TryLookupPositiveLruLocked(
        LinkedList<PositiveEntry> lru,
        Dictionary<ulong, List<LinkedListNode<PositiveEntry>>> index,
        ulong hash,
        ReadOnlySpan<byte> keyUtf8,
        out byte* valPtr,
        out int valLen)
    {
        if (index.TryGetValue(hash, out var bucket))
        {
            for (var i = 0; i < bucket.Count; i++)
            {
                var node = bucket[i];
                if (node.Value.KeyBytes.AsSpan().SequenceEqual(keyUtf8))
                {
                    if (!ReferenceEquals(lru.First, node))
                    {
                        lru.Remove(node);
                        lru.AddFirst(node);
                    }

                    valPtr = node.Value.ValPtr;
                    valLen = node.Value.ValLen;
                    return true;
                }
            }
        }

        valPtr = null;
        valLen = 0;
        return false;
    }

    private bool IsInNegativeLruLocked(ulong hash, ReadOnlySpan<byte> keyUtf8)
    {
        if (keyUtf8.Length > NegativeMaxEntryBytes ||
            !this.negativeIndex.TryGetValue(hash, out var bucket))
        {
            return false;
        }

        for (var i = 0; i < bucket.Count; i++)
        {
            var node = bucket[i];
            if (node.Value.KeyBytes.AsSpan().SequenceEqual(keyUtf8))
            {
                if (!ReferenceEquals(this.negativeLru.First, node))
                {
                    this.negativeLru.Remove(node);
                    this.negativeLru.AddFirst(node);
                }

                return true;
            }
        }

        return false;
    }

    private void ScheduleOrFreeNativePointer(nint ptr)
    {
        if (ptr == 0)
        {
            return;
        }

        if (this.enqueueDeferredFree != null)
        {
            this.enqueueDeferredFree(ptr);
        }
        else
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static void AddToBucket<T>(
        Dictionary<ulong, List<LinkedListNode<T>>> index,
        ulong hash,
        LinkedListNode<T> node)
    {
        if (!index.TryGetValue(hash, out var list))
        {
            list = new List<LinkedListNode<T>>(1);
            index[hash] = list;
        }

        list.Add(node);
    }

    private static void RemoveFromBucket<T>(
        Dictionary<ulong, List<LinkedListNode<T>>> index,
        ulong hash,
        LinkedListNode<T> node)
    {
        if (!index.TryGetValue(hash, out var list))
        {
            return;
        }

        list.Remove(node);
        if (list.Count == 0)
        {
            index.Remove(hash);
        }
    }

    private static void WriteNullTerminated(byte[] source, byte* destination)
    {
        if (source.Length > 0)
        {
            fixed (byte* srcPtr = source)
            {
                Buffer.MemoryCopy(srcPtr, destination, source.Length, source.Length);
            }
        }

        destination[source.Length] = 0;
    }
}
