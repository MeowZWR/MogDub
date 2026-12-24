using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;

namespace MogDub.Core;

internal sealed class PlayerNameCache
{
    private const long ScanIntervalTicks = TimeSpan.TicksPerMillisecond * 1500;

    private readonly IObjectTable? objectTable;
    private string[] cachedNames = Array.Empty<string>();
    private long version;
    private long lastScanUtcTicks;

    public PlayerNameCache(IObjectTable? objectTable)
    {
        this.objectTable = objectTable;
    }

    public string[] Snapshot => this.cachedNames;

    public long Version => Volatile.Read(ref this.version);

    public void Update(bool isRecordingActive)
    {
        if (!isRecordingActive || this.objectTable is null)
        {
            if (this.cachedNames.Length != 0)
            {
                this.cachedNames = Array.Empty<string>();
                Interlocked.Increment(ref this.version);
            }

            this.lastScanUtcTicks = 0;
            return;
        }

        var nowTicks = DateTime.UtcNow.Ticks;
        if (this.lastScanUtcTicks != 0 && nowTicks - this.lastScanUtcTicks < ScanIntervalTicks)
        {
            return;
        }

        this.lastScanUtcTicks = nowTicks;

        try
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            var localPlayer = this.objectTable.LocalPlayer;
            if (localPlayer != null)
            {
                var localName = localPlayer.Name.TextValue;
                if (!string.IsNullOrWhiteSpace(localName))
                {
                    names.Add(localName);
                }
            }

            var count = this.objectTable.Length;
            for (var i = 0; i < count; i++)
            {
                var obj = this.objectTable[i];
                if (obj is IPlayerCharacter player)
                {
                    var name = player.Name.TextValue;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        names.Add(name);
                    }
                }
            }

            if (names.Count == 0)
            {
                if (this.cachedNames.Length != 0)
                {
                    this.cachedNames = Array.Empty<string>();
                    Interlocked.Increment(ref this.version);
                }

                return;
            }

            // Sort longer names first so full names replace before partial substrings
            var next = names
                .OrderByDescending(static n => n.Length)
                .ThenBy(static n => n, StringComparer.Ordinal)
                .ToArray();
            if (!AreStringArraysEqual(this.cachedNames, next))
            {
                this.cachedNames = next;
                Interlocked.Increment(ref this.version);
            }
        }
        catch
        {
            // Keep existing snapshot on transient object table access failure
        }
    }

    public static bool ContainsAny(string text, string[] playerNames)
    {
        if (playerNames.Length == 0 || string.IsNullOrEmpty(text))
        {
            return false;
        }

        for (var i = 0; i < playerNames.Length; i++)
        {
            var name = playerNames[i];
            if (!string.IsNullOrEmpty(name) && text.Contains(name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool AreStringArraysEqual(string[] left, string[] right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        for (var i = 0; i < left.Length; i++)
        {
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
