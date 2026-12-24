using System;
using System.Text;
using MogDub.Core;

namespace MogDub.Tests;

internal static unsafe class ImGuiWindowGeometrySynchronizerTests
{
    [TestFact]
    public static void WindowNameRemapping_RecordsUpdatesRemovesAndBoundsEntries()
    {
        var sync = new ImGuiWindowGeometrySynchronizer(_ => 0);
        Assert.False(sync.HasTranslatedWindowNames);

        var orig1 = ToNullTerminatedUtf8("Settings###MainWindow");
        var trans1 = ToNullTerminatedUtf8("设置###MainWindow");
        var trans1Updated = ToNullTerminatedUtf8("系统设置###MainWindow");

        fixed (byte* pOrig1 = orig1)
        fixed (byte* pTrans1 = trans1)
        fixed (byte* pTrans1Updated = trans1Updated)
        {
            // Identical or null pointers should be ignored
            sync.RecordTranslatedWindowName(null, pTrans1);
            sync.RecordTranslatedWindowName(pOrig1, null);
            sync.RecordTranslatedWindowName(pOrig1, pOrig1);
            Assert.False(sync.HasTranslatedWindowNames);

            // Record initial mapping
            sync.RecordTranslatedWindowName(pOrig1, pTrans1);
            Assert.True(sync.HasTranslatedWindowNames);
            Assert.True(sync.TryGetTranslatedWindowName(pOrig1, out var fetched));
            Assert.Equal("设置###MainWindow", DecodeNullTerminatedUtf8(fetched));

            // Recording identical translation again should keep the exact same byte[] instance (zero re-allocation)
            sync.RecordTranslatedWindowName(pOrig1, pTrans1);
            Assert.True(sync.TryGetTranslatedWindowName(pOrig1, out var fetchedSame));
            Assert.True(ReferenceEquals(fetched, fetchedSame), "Expected identical translation to reuse cached UTF-8 buffer.");

            // Updating translation should replace the stored UTF-8 buffer
            sync.RecordTranslatedWindowName(pOrig1, pTrans1Updated);
            Assert.True(sync.TryGetTranslatedWindowName(pOrig1, out var fetchedUpdated));
            Assert.Equal("系统设置###MainWindow", DecodeNullTerminatedUtf8(fetchedUpdated));

            // Removing should clear the entry and drop HasTranslatedWindowNames to false
            sync.RemoveTranslatedWindowName(pOrig1);
            Assert.False(sync.HasTranslatedWindowNames);
            Assert.False(sync.TryGetTranslatedWindowName(pOrig1, out _));
        }

        // Capacity cap (512): inserting 600 unique windows must stay bounded at 512
        for (var i = 0; i < 600; i++)
        {
            var o = ToNullTerminatedUtf8($"Window_{i}");
            var t = ToNullTerminatedUtf8($"窗口_{i}");
            fixed (byte* pO = o)
            fixed (byte* pT = t)
            {
                sync.RecordTranslatedWindowName(pO, pT);
            }
        }

        var firstOrig = ToNullTerminatedUtf8("Window_0");
        var overflowOrig = ToNullTerminatedUtf8("Window_599");
        fixed (byte* pFirst = firstOrig)
        fixed (byte* pOverflow = overflowOrig)
        {
            Assert.True(sync.TryGetTranslatedWindowName(pFirst, out _), "Expected earlier entries within capacity to be tracked.");
            Assert.False(sync.TryGetTranslatedWindowName(pOverflow, out _), "Expected entries beyond capacity cap to be ignored.");
        }

        sync.Clear();
        Assert.False(sync.HasTranslatedWindowNames);
    }

    private static byte[] ToNullTerminatedUtf8(string text)
    {
        var len = Encoding.UTF8.GetByteCount(text);
        var bytes = new byte[len + 1];
        Encoding.UTF8.GetBytes(text, bytes);
        bytes[len] = 0;
        return bytes;
    }

    private static string DecodeNullTerminatedUtf8(byte[] bytes)
    {
        Assert.True(bytes.Length > 0 && bytes[^1] == 0, "Expected null-terminated UTF-8 buffer.");
        return Encoding.UTF8.GetString(bytes, 0, bytes.Length - 1);
    }
}
