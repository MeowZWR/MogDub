using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using MogDub.Core;
using MogDub.Models;

namespace MogDub.UI;

public sealed class MainWindow : Window, IDisposable
{
    private const string VersionMismatchTooltip =
        "目标插件已更新，原有词条的汉化依然自动生效；仅当发现界面新增了未汉化文本时，切到译制模式点击录制增量补充即可，无需重新录制全部内容。";

    private static readonly Vector4 EmeraldColor = new(0.22f, 0.78f, 0.45f, 1.0f);
    private static readonly Vector4 AmberColor = new(0.95f, 0.68f, 0.20f, 1.0f);
    private static readonly Vector4 RecordStripColor = new(0.92f, 0.30f, 0.24f, 1.0f);
    private static readonly Vector4 RecordButtonColor = new(0.78f, 0.18f, 0.18f, 1.0f);
    private static readonly Vector4 RecordButtonHoverColor = new(0.90f, 0.24f, 0.24f, 1.0f);
    private static readonly Vector4 RecordButtonActiveColor = new(0.65f, 0.12f, 0.12f, 1.0f);
    private static readonly Vector4 DisabledStripColor = new(0.45f, 0.48f, 0.52f, 1.0f);
    private static readonly Vector4 MutedTextColor = new(0.62f, 0.65f, 0.70f, 1.0f);
    private static readonly Vector4 CardBgColor = new(0.11f, 0.12f, 0.15f, 0.55f);
    private static readonly Vector4 SubtleBorderColor = new(0.32f, 0.35f, 0.40f, 0.55f);
    private static readonly Vector4 ModeActiveColor = new(0.20f, 0.48f, 0.80f, 1.0f);
    private static readonly Vector4 ModeActiveHoverColor = new(0.25f, 0.56f, 0.90f, 1.0f);
    private static readonly Vector4 ModeInactiveColor = new(0.20f, 0.22f, 0.26f, 0.90f);
    private static readonly Vector4 ModeInactiveHoverColor = new(0.28f, 0.31f, 0.36f, 0.95f);
    private static readonly Vector4 SourceBadgeColor = new(0.35f, 0.72f, 0.95f, 1.0f);
    private static readonly Vector4 IconBtnBgColor = new(0.18f, 0.20f, 0.24f, 0.55f);
    private static readonly Vector4 IconBtnHoverBgColor = new(0.26f, 0.29f, 0.35f, 0.78f);
    private static readonly Vector4 IconBtnActiveBgColor = new(0.14f, 0.16f, 0.20f, 0.85f);
    private static readonly Vector4 IconBtnBorderColor = new(0.46f, 0.50f, 0.58f, 0.45f);
    private static readonly Vector4 IconGlyphDefaultColor = new(0.80f, 0.83f, 0.88f, 1.0f);
    private static readonly Vector4 IconGlyphHoverColor = new(1.0f, 1.0f, 1.0f, 1.0f);
    private static readonly Vector4 DangerTextColor = new(0.94f, 0.42f, 0.40f, 1.0f);
    private static readonly Vector4 CapsuleOffBgColor = new(0.20f, 0.22f, 0.26f, 0.72f);
    private static readonly Vector4 CapsuleOffHoverBgColor = new(0.26f, 0.29f, 0.34f, 0.85f);
    private static readonly Vector4 CapsuleOnHoverColor = new(0.26f, 0.84f, 0.50f, 1.0f);
    private static readonly Vector4 CapsuleBorderColor = new(0.48f, 0.52f, 0.60f, 0.55f);
    private static readonly Vector4 CapsuleKnobColor = new(0.95f, 0.96f, 0.98f, 1.0f);

    private readonly Configuration configuration;
    private readonly TranslationRepository repository;
    private readonly OnlineTranslationService onlineService;
    private readonly TextRecorder recorder;
    private readonly PluginContextTracker contextTracker;
    private readonly ImGuiHookManager hookManager;
    private readonly DiagnosticWindow diagnosticWindow;
    private readonly IPluginLog log;
    private readonly HashSet<uint> hoveredIconIds = new();
    private readonly ConcurrentDictionary<string, byte> activeStaticScans = new(StringComparer.OrdinalIgnoreCase);

    private string pluginSearchFilter = string.Empty;
    private string? pendingRemovePlugin;
    private bool removeAlsoDeleteOfficialFile = true;
    private volatile string statusNotice = string.Empty;
    private int importDialogActive;

    public MainWindow(
        Configuration configuration,
        TranslationRepository repository,
        OnlineTranslationService onlineService,
        TextRecorder recorder,
        PluginContextTracker contextTracker,
        ImGuiHookManager hookManager,
        DiagnosticWindow diagnosticWindow,
        IPluginLog log)
        : base("MogDub - 莫古同传###MogDubMainWindow")
    {
        this.configuration = configuration;
        this.repository = repository;
        this.onlineService = onlineService;
        this.recorder = recorder;
        this.contextTracker = contextTracker;
        this.hookManager = hookManager;
        this.diagnosticWindow = diagnosticWindow;
        this.log = log;

        this.onlineService.StatusNoticeReceived += this.OnOnlineStatusNotice;

        this.SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(420, 360),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
        this.Size = new Vector2(480, 520);
        this.SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        var loadedPlugins = this.contextTracker.GetDiscoveredPluginInfos();
        var loadedByName = new Dictionary<string, DiscoveredPluginInfo>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < loadedPlugins.Count; i++)
        {
            loadedByName[loadedPlugins[i].InternalName] = loadedPlugins[i];
        }

        var infos = this.repository.GetAllPluginInfos();
        var infoByName = new Dictionary<string, PluginTranslationInfo>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < infos.Count; i++)
        {
            infoByName[infos[i].InternalName] = infos[i];
        }

        var managedAndLoadedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in infoByName.Keys)
        {
            managedAndLoadedNames.Add(name);
        }

        foreach (var managed in this.configuration.ManagedPlugins)
        {
            if (!string.IsNullOrWhiteSpace(managed))
            {
                managedAndLoadedNames.Add(managed);
            }
        }

        var sortedNames = managedAndLoadedNames
            .OrderBy(static n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 1. Top Control Bar (single line)
        this.DrawTopControlBar();
        ImGui.Separator();

        // 2. Add Plugin Bar (available in both User Mode and Author Mode)
        this.DrawAddPluginBar(loadedPlugins, managedAndLoadedNames);
        ImGui.Separator();

        // 3. Responsive Card Grid
        var scale = ImGuiHelpers.GlobalScale;
        var footerHeight = ImGui.GetFrameHeight() + ImGui.GetTextLineHeight() + (16f * scale);
        this.DrawPluginCardGrid(sortedNames, infoByName, loadedByName, footerHeight);

        // 4. Bottom Status Bar
        this.DrawBottomStatusBar(loadedPlugins.Count, infos);

        // 5. Remove Confirmation Modal
        this.DrawRemoveConfirmModal();
    }

    private void DrawTopControlBar()
    {
        var scale = ImGuiHelpers.GlobalScale;

        // Left: Global enable capsule toggle + label
        var globalEnabled = this.configuration.GlobalEnabled;
        if (DrawCapsuleToggle("###GlobalEnabledToggle", ref globalEnabled))
        {
            this.configuration.GlobalEnabled = globalEnabled;
            this.configuration.Save();
            this.contextTracker.SyncPlugins();
            this.statusNotice = globalEnabled ? "已开启全局汉化。" : "已关闭全局汉化。";
        }

        SetItemTooltip(globalEnabled ? "点击关闭全局汉化总开关" : "点击开启全局汉化总开关");

        ImGui.SameLine(0f, 8f * scale);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("全局启用");
        if (ImGui.IsItemClicked())
        {
            this.configuration.GlobalEnabled = !this.configuration.GlobalEnabled;
            this.configuration.Save();
            this.contextTracker.SyncPlugins();
            this.statusNotice = this.configuration.GlobalEnabled ? "已开启全局汉化。" : "已关闭全局汉化。";
        }

        // Right: Segmented Mode Control (用户模式 / 译制模式)
        var segmentBtnWidth = 82f * scale;
        var totalSegmentWidth = segmentBtnWidth * 2f;
        var targetX = ImGui.GetWindowContentRegionMax().X - totalSegmentWidth;
        if (targetX > ImGui.GetCursorPosX() + (12f * scale))
        {
            ImGui.SameLine();
            ImGui.SetCursorPosX(targetX);
        }
        else
        {
            ImGui.SameLine(0f, 12f * scale);
        }

        var isAuthorMode = this.configuration.IsAuthorMode;
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(0f, 0f));

        // User Mode button
        ImGui.PushStyleColor(ImGuiCol.Button, !isAuthorMode ? ModeActiveColor : ModeInactiveColor);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, !isAuthorMode ? ModeActiveHoverColor : ModeInactiveHoverColor);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, ModeActiveColor);
        if (ImGui.Button("用户模式###ModeUser", new Vector2(segmentBtnWidth, 0f)))
        {
            if (this.configuration.IsAuthorMode)
            {
                this.configuration.IsAuthorMode = false;
                this.configuration.Save();
            }
        }
        ImGui.PopStyleColor(3);
        SetItemTooltip("精简视图：查看各插件汉化进度与一键开关");

        ImGui.SameLine();

        // Author Mode button
        ImGui.PushStyleColor(ImGuiCol.Button, isAuthorMode ? ModeActiveColor : ModeInactiveColor);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, isAuthorMode ? ModeActiveHoverColor : ModeInactiveHoverColor);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, ModeActiveColor);
        if (ImGui.Button("译制模式###ModeAuthor", new Vector2(segmentBtnWidth, 0f)))
        {
            if (!this.configuration.IsAuthorMode)
            {
                this.configuration.IsAuthorMode = true;
                this.configuration.Save();
            }
        }
        ImGui.PopStyleColor(3);
        SetItemTooltip("工作台视图：录制文本、增量导出、清理词条与发版导出");

        ImGui.PopStyleVar();
    }

    private void DrawAddPluginBar(
        IReadOnlyList<DiscoveredPluginInfo> loadedPlugins,
        HashSet<string> existingNames)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var candidates = new List<DiscoveredPluginInfo>();
        var onlineCandidateCount = 0;

        for (var i = 0; i < loadedPlugins.Count; i++)
        {
            var candidate = loadedPlugins[i];
            if (!existingNames.Contains(candidate.InternalName))
            {
                candidates.Add(candidate);
                if (this.onlineService.HasOnlineTranslation(candidate.InternalName))
                {
                    onlineCandidateCount++;
                }
            }
        }

        candidates.Sort((a, b) =>
        {
            var aOnline = this.onlineService.HasOnlineTranslation(a.InternalName);
            var bOnline = this.onlineService.HasOnlineTranslation(b.InternalName);
            if (aOnline != bOnline)
            {
                return aOnline ? -1 : 1;
            }

            var cmp = string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
            return cmp != 0
                ? cmp
                : string.Compare(a.InternalName, b.InternalName, StringComparison.OrdinalIgnoreCase);
        });

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("添加插件：");
        ImGui.SameLine();

        var preview = candidates.Count == 0
            ? "暂无可添加的已加载第三方插件"
            : onlineCandidateCount > 0
                ? $"选择已加载插件（{candidates.Count} 个可添加，{onlineCandidateCount} 个有在线翻译）..."
                : $"选择已加载插件（{candidates.Count} 个可添加）...";

        ImGui.SetNextItemWidth(Math.Max(220f * scale, ImGui.GetContentRegionAvail().X));
        if (ImGui.BeginCombo("###AddLoadedPluginCombo", preview))
        {
            ImGui.SetNextItemWidth(-1f);
            if (ImGui.IsWindowAppearing())
            {
                ImGui.SetKeyboardFocusHere();
            }

            ImGui.InputTextWithHint("###PluginComboSearch", "搜索插件名或 InternalName...", ref this.pluginSearchFilter, 128);
            ImGui.Separator();

            var filter = this.pluginSearchFilter.Trim();
            var shownCount = 0;
            var drawList = ImGui.GetWindowDrawList();
            var textFont = ImGui.GetFont();
            var textFontSize = ImGui.GetFontSize();
            var textColorU32 = ImGui.GetColorU32(ImGuiCol.Text);
            var badgeColorU32 = ImGui.ColorConvertFloat4ToU32(EmeraldColor);
            var rowHeight = ImGui.GetTextLineHeightWithSpacing();
            var padX = 4f * scale;
            const string onlineBadgeText = "有在线翻译";
            var badgeWidth = ImGui.CalcTextSize(onlineBadgeText).X;

            for (var i = 0; i < candidates.Count; i++)
            {
                var plugin = candidates[i];
                if (!string.IsNullOrEmpty(filter) &&
                    !plugin.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                    !plugin.InternalName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                shownCount++;
                var hasOnline = this.onlineService.HasOnlineTranslation(plugin.InternalName);
                var availWidth = MathF.Max(180f * scale, ImGui.GetContentRegionAvail().X);
                var leftLabel = string.Equals(plugin.DisplayName, plugin.InternalName, StringComparison.OrdinalIgnoreCase)
                    ? plugin.DisplayName
                    : $"{plugin.DisplayName} ({plugin.InternalName})";

                var clicked = ImGui.Selectable(
                    $"###AddCandidate_{plugin.InternalName}",
                    false,
                    ImGuiSelectableFlags.None,
                    new Vector2(availWidth, rowHeight));

                var rectMin = ImGui.GetItemRectMin();
                var rectMax = ImGui.GetItemRectMax();
                var textY = rectMin.Y + ((rectMax.Y - rectMin.Y) - textFontSize) * 0.5f;

                var leftMaxX = rectMax.X - padX;
                if (hasOnline)
                {
                    var badgeX = rectMax.X - padX - badgeWidth;
                    drawList.AddText(textFont, textFontSize, new Vector2(badgeX, textY), badgeColorU32, onlineBadgeText);
                    leftMaxX = badgeX - (10f * scale);
                }

                var clipMaxX = MathF.Max(rectMin.X + padX, leftMaxX);
                drawList.PushClipRect(new Vector2(rectMin.X, rectMin.Y), new Vector2(clipMaxX, rectMax.Y), true);
                drawList.AddText(textFont, textFontSize, new Vector2(rectMin.X + padX, textY), textColorU32, leftLabel);
                drawList.PopClipRect();

                if (clicked)
                {
                    if (this.configuration.ManagedPlugins.Add(plugin.InternalName))
                    {
                        this.configuration.Save();
                        this.statusNotice = hasOnline
                            ? $"已添加插件：{plugin.DisplayName}，请在卡片上点击「下载在线词库」。"
                            : $"已添加插件：{plugin.DisplayName} ({plugin.InternalName})。";
                    }

                    this.pluginSearchFilter = string.Empty;
                    ImGui.CloseCurrentPopup();
                }
            }

            if (shownCount == 0)
            {
                ImGui.TextColored(MutedTextColor, "无匹配的已加载插件");
            }

            ImGui.EndCombo();
        }
    }

    private void DrawPluginCardGrid(
        IReadOnlyList<string> sortedNames,
        Dictionary<string, PluginTranslationInfo> infoByName,
        Dictionary<string, DiscoveredPluginInfo> loadedByName,
        float footerHeight)
    {
        if (ImGui.BeginChild(
            "###PluginCardGrid",
            new Vector2(0f, -footerHeight),
            false,
            ImGuiWindowFlags.None))
        {
            if (sortedNames.Count == 0)
            {
                ImGui.Spacing();
                ImGui.TextColored(
                    MutedTextColor,
                    this.configuration.IsAuthorMode
                        ? "当前暂无管理中的插件，请在上方「添加插件」下拉列表中选择已加载的第三方插件开始下载或录制。"
                        : "当前暂无管理中的插件，请在上方「添加插件」下拉列表中选择已加载的第三方插件，并按需下载在线词库。");
            }
            else
            {
                var scale = ImGuiHelpers.GlobalScale;
                var cardWidth = ImGui.GetContentRegionAvail().X;
                var isImportBusy = Volatile.Read(ref this.importDialogActive) != 0;

                for (var i = 0; i < sortedNames.Count; i++)
                {
                    var name = sortedNames[i];
                    infoByName.TryGetValue(name, out var info);
                    var canonicalName = info?.InternalName ?? name;
                    loadedByName.TryGetValue(canonicalName, out var loadedInfo);

                    this.DrawPluginCard(
                        canonicalName,
                        info,
                        loadedInfo,
                        cardWidth,
                        isImportBusy);

                    if (i < sortedNames.Count - 1)
                    {
                        ImGui.Dummy(new Vector2(0f, 6f * scale));
                    }
                }
            }
        }

        ImGui.EndChild();
    }

    private void DrawPluginCard(
        string canonicalName,
        PluginTranslationInfo? info,
        DiscoveredPluginInfo? loadedInfo,
        float cardWidth,
        bool isImportBusy)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var padX = 10f * scale;
        var padY = 7f * scale;
        var stripWidth = 3f * scale;
        var rounding = 6f * scale;
        var leftContentInset = stripWidth + (8f * scale);
        var contentWidth = MathF.Max(120f * scale, cardWidth - leftContentInset - padX);

        var pluginEnabled = !this.configuration.DisabledPlugins.Contains(canonicalName);
        var isRecordingThis = this.configuration.RecordingEnabled &&
                              string.Equals(this.configuration.RecordingTargetPlugin, canonicalName, StringComparison.OrdinalIgnoreCase);
        var isScanningThis = this.activeStaticScans.ContainsKey(canonicalName);
        var onlineState = this.onlineService.GetPluginOnlineState(canonicalName, info);

        var displayName = loadedInfo?.DisplayName ?? canonicalName;
        var loadedVersion = loadedInfo?.Version ?? string.Empty;
        var jsonVersion = info?.PluginVersion ?? string.Empty;
        var effectiveVersion = !string.IsNullOrWhiteSpace(loadedVersion)
            ? loadedVersion
            : !string.IsNullOrWhiteSpace(jsonVersion)
                ? jsonVersion
                : this.recorder.GetPluginVersion(canonicalName);

        var translated = info?.TranslatedEntries ?? 0;
        var total = info?.TotalEntries ?? 0;
        var newCapturedCount = this.recorder.GetNewUntranslatedCount(canonicalName, this.repository);

        var stripColor = isRecordingThis
            ? RecordStripColor
            : pluginEnabled
                ? EmeraldColor
                : DisabledStripColor;
        var borderColor = isRecordingThis ? RecordStripColor : SubtleBorderColor;
        var borderSize = (isRecordingThis ? 1.5f : 1.0f) * scale;

        ImGui.PushID(canonicalName);

        var cardMin = ImGui.GetCursorScreenPos();
        var contentOrigin = new Vector2(cardMin.X + leftContentInset, cardMin.Y + padY);
        var contentRightScreenX = cardMin.X + cardWidth - padX;
        var drawList = ImGui.GetWindowDrawList();

        drawList.ChannelsSplit(2);
        drawList.ChannelsSetCurrent(1);

        ImGui.SetCursorScreenPos(contentOrigin);
        ImGui.BeginGroup();
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(5f * scale, 4f * scale));

        var dimmed = !pluginEnabled && !isRecordingThis;
        if (dimmed)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0.58f);
        }

        // --- Row 1: Display Name + InternalName + Top-Right Capsule Toggle ---
        var capsuleWidth = 36f * scale;
        var canOpenUi = loadedInfo is { CanOpenUi: true };
        var nameLinkId = ImGui.GetID("###PluginNameLink");

        ImGui.AlignTextToFramePadding();
        if (canOpenUi)
        {
            var wasHovered = this.hoveredIconIds.Contains(nameLinkId);
            if (wasHovered)
            {
                ImGui.TextColored(SourceBadgeColor, displayName);
            }
            else
            {
                ImGui.TextUnformatted(displayName);
            }

            var nameHovered = ImGui.IsItemHovered();
            if (nameHovered)
            {
                this.hoveredIconIds.Add(nameLinkId);
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

                var textMin = ImGui.GetItemRectMin();
                var textMax = ImGui.GetItemRectMax();
                var underlineY = textMax.Y - (1f * scale);
                drawList.AddLine(
                    new Vector2(textMin.X, underlineY),
                    new Vector2(textMax.X, underlineY),
                    ImGui.ColorConvertFloat4ToU32(SourceBadgeColor),
                    1f * scale);
            }
            else
            {
                this.hoveredIconIds.Remove(nameLinkId);
            }

            if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
            {
                this.contextTracker.TryOpenPluginUi(canonicalName, preferConfigUi: false, out var notice);
                this.statusNotice = notice;
            }
            else if (loadedInfo!.HasConfigUi && ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                this.contextTracker.TryOpenPluginUi(canonicalName, preferConfigUi: true, out var notice);
                this.statusNotice = notice;
            }

            var openUiTooltip = loadedInfo!.HasMainUi && loadedInfo.HasConfigUi
                ? "点击打开插件主界面（右键打开设置界面）"
                : loadedInfo.HasMainUi
                    ? "点击打开插件界面"
                    : "点击打开插件设置界面";
            SetItemTooltip(openUiTooltip);
        }
        else
        {
            this.hoveredIconIds.Remove(nameLinkId);
            ImGui.TextUnformatted(displayName);
            SetItemTooltip(loadedInfo is { IsLoaded: true }
                ? "该插件未提供可打开的主界面或设置界面入口"
                : "目标插件当前未加载，无法打开界面");
        }

        if (!string.Equals(displayName, canonicalName, StringComparison.OrdinalIgnoreCase))
        {
            ImGui.SameLine(0f, 6f * scale);
            ImGui.TextColored(MutedTextColor, canonicalName);
        }

        if (dimmed)
        {
            ImGui.PopStyleVar();
        }

        ImGui.SameLine();
        var toggleTargetScreenX = MathF.Max(ImGui.GetCursorScreenPos().X + (6f * scale), contentRightScreenX - capsuleWidth);
        ImGui.SetCursorScreenPos(new Vector2(toggleTargetScreenX, ImGui.GetCursorScreenPos().Y));
        var toggledState = pluginEnabled;
        if (DrawCapsuleToggle("###TogglePluginEnable", ref toggledState))
        {
            if (!toggledState)
            {
                this.configuration.DisabledPlugins.Add(canonicalName);
            }
            else
            {
                this.configuration.DisabledPlugins.Remove(canonicalName);
            }

            this.configuration.Save();
            this.contextTracker.SyncPlugins();
        }

        SetItemTooltip(pluginEnabled ? "点击禁用该插件汉化" : "点击启用该插件汉化");

        if (dimmed)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0.58f);
        }

        // --- Row 2: Source Badge + Version Status Badge + Recording Indicator ---
        var sourceText = info is null
            ? (onlineState.HasOnlinePack ? "未下载" : "未加载")
            : info.PriorityMode == TranslationPriorityMode.BundledOnly && info.BundledPath != null
                ? "仅用在线"
                : FormatSourceLabel(info.Source);
        ImGui.TextColored(info is null ? MutedTextColor : SourceBadgeColor, $"[{sourceText}]");

        ImGui.SameLine(0f, 8f * scale);
        this.DrawVersionBadge(jsonVersion, loadedVersion);

        if (isScanningThis)
        {
            ImGui.SameLine(0f, 10f * scale);
            ImGui.TextColored(SourceBadgeColor, "● 静态扫描中...");
        }
        else if (isRecordingThis)
        {
            ImGui.SameLine(0f, 10f * scale);
            var recLabel = newCapturedCount > 0 ? $"● 录制中 (+{newCapturedCount})" : "● 录制中";
            ImGui.TextColored(RecordStripColor, recLabel);
        }
        else if (this.configuration.IsAuthorMode && newCapturedCount > 0)
        {
            ImGui.SameLine(0f, 10f * scale);
            ImGui.TextColored(EmeraldColor, $"+{newCapturedCount} 新词条");
        }
        else if (!this.configuration.IsAuthorMode &&
                 info?.BundledPath != null &&
                 info?.UserOverridePath != null &&
                 !info.HasBundledUpdate)
        {
            const string switchBackLabel = "切回在线";
            var btnWidth = ImGui.CalcTextSize(switchBackLabel).X + (14f * scale);
            var sameLineX = ImGui.GetItemRectMax().X + (8f * scale);
            if (sameLineX + btnWidth <= contentRightScreenX)
            {
                ImGui.SameLine();
                ImGui.SetCursorScreenPos(new Vector2(contentRightScreenX - btnWidth, ImGui.GetItemRectMin().Y - (2f * scale)));
            }

            if (DrawCompactActionButton($"{switchBackLabel}###SwitchToBundled_{canonicalName}"))
            {
                var result = this.repository.AdoptBundledAndArchiveUserOverride(canonicalName);
                if (result.Success)
                {
                    this.contextTracker.SyncPlugins();
                }

                this.statusNotice = result.Message;
            }

            SetItemTooltip("切回在线词库（当前本地覆盖文件将自动备份至 Translations/_backup 目录）");
        }

        if (this.configuration.IsAuthorMode && info?.BundledPath != null)
        {
            this.DrawPriorityModeDropdown(canonicalName, info.PriorityMode, contentRightScreenX);
        }

        // --- Row 3: Progress Bar (custom centered overlay text for pixel-accurate vertical alignment) ---
        var fraction = total > 0 ? Math.Clamp((float)translated / total, 0f, 1f) : 0f;
        var percent = total > 0 ? (int)Math.Round(fraction * 100f) : 0;
        var progressOverlay = total == 0 && onlineState.HasOnlinePack && onlineState.RemotePack != null
            ? $"未下载 · 在线 {onlineState.RemotePack.TranslatedCount} 条"
            : $"{translated} / {total} ({percent}%)";
        var barHeight = MathF.Max(16f * scale, ImGui.GetTextLineHeight() + (2f * scale));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.ProgressBar(fraction, new Vector2(contentWidth, barHeight), string.Empty);
        ImGui.PopStyleVar();

        var barMin = ImGui.GetItemRectMin();
        var barMax = ImGui.GetItemRectMax();
        var overlaySize = ImGui.CalcTextSize(progressOverlay);
        var overlayPos = new Vector2(
            barMin.X + ((barMax.X - barMin.X) - overlaySize.X) * 0.5f,
            barMin.Y + ((barMax.Y - barMin.Y) - overlaySize.Y) * 0.5f);
        drawList.AddText(overlayPos, ImGui.GetColorU32(ImGuiCol.Text), progressOverlay);

        if (dimmed)
        {
            ImGui.PopStyleVar();
        }

        // --- Online Translation Controls (Download / Update / Auto-Update / User-Mode Remove) ---
        if (!this.configuration.IsAuthorMode ||
            onlineState.HasOnlinePack ||
            onlineState.IsOfficialDownloaded ||
            !string.IsNullOrEmpty(onlineState.LastError))
        {
            this.DrawOnlinePackRow(canonicalName, info, onlineState, contentRightScreenX);
        }

        // --- Online Update Notification Banner (when user override exists) ---
        if (info?.HasBundledUpdate == true)
        {
            this.DrawBundledUpdateBanner(canonicalName, contentRightScreenX);
        }

        // --- Row 4 (Author Mode Only): Static Scan + Record + Export + Import + More ---
        if (this.configuration.IsAuthorMode)
        {
            this.DrawAuthorCardActions(canonicalName, effectiveVersion, isScanningThis, isRecordingThis, isImportBusy, contentRightScreenX);
        }

        ImGui.PopStyleVar();
        ImGui.EndGroup();

        var contentBottomY = ImGui.GetItemRectMax().Y;
        var cardMax = new Vector2(cardMin.X + cardWidth, contentBottomY + padY);

        drawList.ChannelsSetCurrent(0);
        drawList.AddRectFilled(
            cardMin,
            cardMax,
            ImGui.ColorConvertFloat4ToU32(CardBgColor),
            rounding);
        drawList.AddRectFilled(
            cardMin,
            new Vector2(cardMin.X + stripWidth, cardMax.Y),
            ImGui.ColorConvertFloat4ToU32(stripColor),
            rounding,
            ImDrawFlags.RoundCornersLeft);
        drawList.AddRect(
            cardMin,
            cardMax,
            ImGui.ColorConvertFloat4ToU32(borderColor),
            rounding,
            ImDrawFlags.None,
            borderSize);
        drawList.ChannelsMerge();

        // Advance cursor cleanly to exact bottom of the card without extra trailing spacing
        ImGui.SetCursorScreenPos(new Vector2(cardMin.X, cardMax.Y));
        ImGui.Dummy(new Vector2(cardWidth, 0f));

        ImGui.PopID();
    }

    private void DrawVersionBadge(string jsonVersion, string loadedVersion)
    {
        var hasJsonVer = !string.IsNullOrWhiteSpace(jsonVersion);
        var hasLoadedVer = !string.IsNullOrWhiteSpace(loadedVersion);

        if (hasJsonVer && hasLoadedVer)
        {
            if (AreVersionsEquivalent(jsonVersion, loadedVersion))
            {
                ImGui.TextColored(EmeraldColor, FormatVersionDisplay(jsonVersion));
                SetItemTooltip("译文版本与当前已加载插件版本一致");
            }
            else
            {
                ImGui.TextColored(
                    AmberColor,
                    $"译文 {FormatVersionDisplay(jsonVersion)} → 插件 {FormatVersionDisplay(loadedVersion)}");
                SetItemTooltip(VersionMismatchTooltip);
            }

            return;
        }

        if (hasJsonVer)
        {
            ImGui.TextColored(MutedTextColor, FormatVersionDisplay(jsonVersion));
            SetItemTooltip("译文记录的目标插件版本（目标插件当前未加载）");
            return;
        }

        if (hasLoadedVer)
        {
            ImGui.TextColored(MutedTextColor, FormatVersionDisplay(loadedVersion));
            SetItemTooltip("当前已加载插件版本（尚未导出译文文件）");
            return;
        }

        ImGui.TextColored(MutedTextColor, "未记录版本");
    }

    private void DrawAuthorCardActions(
        string canonicalName,
        string effectiveVersion,
        bool isScanningThis,
        bool isRecordingThis,
        bool isImportBusy,
        float contentRightScreenX)
    {
        var scale = ImGuiHelpers.GlobalScale;

        // 0. Primary Button 0: 一键静态扫描（主力入口，置于录制左侧）
        ImGui.BeginDisabled(isScanningThis);
        if (this.DrawThemedIconTextButton($"###ActionStaticScan_{canonicalName}", FontAwesomeIcon.Microscope, "扫描"))
        {
            this.StartStaticScanForPlugin(canonicalName, effectiveVersion);
        }
        ImGui.EndDisabled();
        SetItemTooltip("静态扫描插件 DLL，一键提取界面文本与动态模板（不修改原文件）");

        // 1. Primary Button 1: 捕获 / 停止（运行时动态录制）
        ImGui.SameLine(0f, 6f * scale);
        if (isRecordingThis)
        {
            if (this.DrawThemedIconTextButton($"###ActionRecord_{canonicalName}", FontAwesomeIcon.Stop, "停止", isRecordingAlert: true))
            {
                this.configuration.RecordingEnabled = false;
                this.configuration.RecordingTargetPlugin = null;
                this.configuration.Save();
                this.statusNotice = $"已停止捕获 {canonicalName}。";
            }

            SetItemTooltip("停止运行时动态录制");
        }
        else
        {
            if (this.DrawThemedIconTextButton($"###ActionRecord_{canonicalName}", FontAwesomeIcon.Circle, "捕获"))
            {
                this.configuration.RecordingEnabled = true;
                this.configuration.RecordingTargetPlugin = canonicalName;
                this.configuration.Save();
                this.statusNotice = $"已开始捕获 {canonicalName}。";
            }

            SetItemTooltip("运行时动态录制（用于补充静态扫描未覆盖的外置文本，需要手动打开对应插件界面）");
        }

        // 2. Primary Button 2: 导出未翻译
        ImGui.SameLine(0f, 6f * scale);
        if (this.DrawThemedIconTextButton($"###ActionExportUntranslated_{canonicalName}", FontAwesomeIcon.ExternalLinkAlt, "导出未翻译"))
        {
            this.ExportUntranslatedToDesktopAndSelect(canonicalName, effectiveVersion);
        }

        SetItemTooltip("导出所有未翻译词条（含最新捕获）到桌面并打开目录");

        // 3. Primary Button 3: 导入合并
        ImGui.SameLine(0f, 6f * scale);
        ImGui.BeginDisabled(isImportBusy);
        if (this.DrawThemedIconTextButton($"###ActionImportMerge_{canonicalName}", FontAwesomeIcon.FolderOpen, "导入合并"))
        {
            this.StartImportJsonForPlugin(canonicalName);
        }
        ImGui.EndDisabled();
        SetItemTooltip("从外部选择翻译好的 JSON 文件导入并合并到本地词典，完成后自动重载生效");

        // 4. Right-aligned More Menu Button: [ ⋯ ]
        var moreBtnWidth = 36f * scale;
        ImGui.SameLine();
        var moreTargetScreenX = MathF.Max(ImGui.GetCursorScreenPos().X + (6f * scale), contentRightScreenX - moreBtnWidth);
        ImGui.SetCursorScreenPos(new Vector2(moreTargetScreenX, ImGui.GetCursorScreenPos().Y));

        var popupId = $"##plugin_more_{canonicalName}";
        if (this.DrawThemedIconButton($"###ActionMore_{canonicalName}", FontAwesomeIcon.EllipsisH, fixedWidth: moreBtnWidth))
        {
            ImGui.OpenPopup(popupId);
        }

        SetItemTooltip("更多（重载、清理、发版导出、移除）");

        if (ImGui.BeginPopup(popupId))
        {
            if (DrawPopupIconMenuItem($"###MenuReload_{canonicalName}", FontAwesomeIcon.SyncAlt, "重新读取本地 JSON"))
            {
                this.repository.ReloadPlugin(canonicalName);
                this.contextTracker.SyncPlugins();
                this.statusNotice = $"已重新读取 {canonicalName} 的本地 JSON 词典。";
                ImGui.CloseCurrentPopup();
            }

            if (DrawPopupIconMenuItem($"###MenuClean_{canonicalName}", FontAwesomeIcon.Broom, "清理无效/重复词条"))
            {
                var result = this.repository.CleanInvalidEntries(canonicalName);
                if (result.Success)
                {
                    this.contextTracker.SyncPlugins();
                }

                this.statusNotice = result.Message;
                ImGui.CloseCurrentPopup();
            }

            SetItemTooltip("清理无效空词条、含中文污染键，以及已被动态规则覆盖的重复静态词条与冗余正则（自动备份至 _backup）");

            if (DrawPopupIconMenuItem($"###MenuRelease_{canonicalName}", FontAwesomeIcon.Archive, "导出发版 JSON"))
            {
                this.ExportReleaseAndOpenFolder(canonicalName, effectiveVersion);
                ImGui.CloseCurrentPopup();
            }

            ImGui.Separator();

            if (DrawPopupIconMenuItem($"###MenuRemove_{canonicalName}", FontAwesomeIcon.TrashAlt, "从管理列表移除", isDanger: true))
            {
                this.OpenRemoveConfirmModal(canonicalName);
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }
    }

    private void DrawOnlinePackRow(
        string canonicalName,
        PluginTranslationInfo? localInfo,
        OnlinePluginState onlineState,
        float contentRightScreenX)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var remotePack = onlineState.RemotePack;

        if (onlineState.HasOnlinePack && !onlineState.IsOfficialDownloaded)
        {
            ImGui.BeginDisabled(onlineState.IsDownloading);
            var btnLabel = onlineState.IsDownloading ? "下载中..." : "下载词库";
            if (DrawCompactActionButton($"{btnLabel}###DownloadOnline_{canonicalName}", accent: true))
            {
                this.StartOnlineDownload(canonicalName, isUpdate: false);
            }

            ImGui.EndDisabled();

            if (remotePack != null)
            {
                SetItemTooltip(
                    $"下载在线词库到 OfficialTranslations 目录\n" +
                    $"目标版本：{FormatRemoteVersion(remotePack.PluginVersion)}  |  已译：{remotePack.TranslatedCount} 条  |  大小：{FormatByteSize(remotePack.SizeBytes)}\n" +
                    $"更新时间：{FormatUtcToLocalDisplay(remotePack.UpdatedAtUtc)}");
            }
        }
        else if (onlineState.IsOfficialDownloaded && onlineState.HasRemoteUpdate)
        {
            ImGui.BeginDisabled(onlineState.IsDownloading);
            var btnLabel = onlineState.IsDownloading ? "更新中..." : "有更新 · 点击更新";
            if (DrawCompactActionButton($"{btnLabel}###UpdateOnline_{canonicalName}", accent: true))
            {
                this.StartOnlineDownload(canonicalName, isUpdate: true);
            }

            ImGui.EndDisabled();

            if (remotePack != null)
            {
                var localVer = FormatRemoteVersion(localInfo?.BundledPluginVersion);
                var remoteVer = FormatRemoteVersion(remotePack.PluginVersion);
                SetItemTooltip(
                    $"检测到在线词库有新版本，点击手动更新\n" +
                    $"当前已下：{localVer} → 在线新版：{remoteVer}（已译 {remotePack.TranslatedCount} 条）\n" +
                    $"更新时间：{FormatUtcToLocalDisplay(remotePack.UpdatedAtUtc)}\n" +
                    "若下载或校验失败，将自动保留本地旧词库。");
            }
        }
        else if (onlineState.IsOfficialDownloaded && onlineState.HasOnlinePack)
        {
            ImGui.AlignTextToFramePadding();
            if (onlineState.IsDownloading)
            {
                ImGui.TextColored(SourceBadgeColor, "更新中...");
            }
            else
            {
                ImGui.BeginGroup();
                ImGui.PushFont(UiBuilder.IconFont);
                ImGui.TextColored(EmeraldColor, FontAwesomeIcon.Check.ToIconString());
                ImGui.PopFont();
                ImGui.SameLine(0f, 4f * scale);
                ImGui.TextColored(EmeraldColor, "已最新");
                ImGui.EndGroup();
                if (remotePack != null)
                {
                    SetItemTooltip(
                        $"当前已下载词库与在线最新一致\n" +
                        $"版本：{FormatRemoteVersion(remotePack.PluginVersion)}  |  已译：{remotePack.TranslatedCount} 条\n" +
                        $"更新时间：{FormatUtcToLocalDisplay(remotePack.UpdatedAtUtc)}");
                }
            }
        }
        else if (onlineState.IsOfficialDownloaded)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(MutedTextColor, "已缓存词库");
            SetItemTooltip("已存在本地缓存的在线词库文件（当前在线索引中未包含该插件或尚未加载索引）");
        }
        else
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(MutedTextColor, "暂无在线词库");
        }

        if (onlineState.HasOnlinePack || onlineState.IsOfficialDownloaded)
        {
            ImGui.SameLine(0f, 8f * scale);
            var autoUpdate = this.configuration.IsAutoUpdateEnabled(canonicalName);
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(2f * scale, 1f * scale));
            if (ImGui.Checkbox($"自动更新###AutoUpdate_{canonicalName}", ref autoUpdate))
            {
                this.configuration.SetAutoUpdateEnabled(canonicalName, autoUpdate);
                this.configuration.Save();
                this.statusNotice = autoUpdate
                    ? $"已开启 {canonicalName} 的在线词库自动更新。"
                    : $"已关闭 {canonicalName} 的在线词库自动更新。";
            }

            ImGui.PopStyleVar();
            SetItemTooltip("开启后，每次刷新在线索引发现新版时自动后台更新；失败时保留本地旧词库");
        }

        if (!this.configuration.IsAuthorMode)
        {
            var removeBtnWidth = 24f * scale;
            ImGui.SameLine();
            var targetX = MathF.Max(ImGui.GetCursorScreenPos().X + (6f * scale), contentRightScreenX - removeBtnWidth);
            ImGui.SetCursorScreenPos(new Vector2(targetX, ImGui.GetCursorScreenPos().Y));
            if (this.DrawThemedIconButton($"###UserRemove_{canonicalName}", FontAwesomeIcon.TrashAlt, fixedWidth: removeBtnWidth))
            {
                this.OpenRemoveConfirmModal(canonicalName);
            }

            SetItemTooltip("从管理列表移除该插件（可选择是否同时删除已下载的在线词库）");
        }

        if (!string.IsNullOrEmpty(onlineState.LastError))
        {
            ImGui.TextColored(DangerTextColor, $"▲ {onlineState.LastError}");
            SetItemTooltip($"{onlineState.LastError}\n本地已有词库未被修改或删除。");
        }
    }

    private void StartOnlineDownload(string canonicalName, bool isUpdate)
    {
        var started = this.onlineService.StartDownloadOrUpdate(
            canonicalName,
            result =>
            {
                this.statusNotice = result.Message;
            });

        if (started)
        {
            this.statusNotice = isUpdate
                ? $"正在后台更新 {canonicalName} 在线词库..."
                : $"正在后台下载 {canonicalName} 在线词库...";
        }
    }

    private void OpenRemoveConfirmModal(string canonicalName)
    {
        this.pendingRemovePlugin = canonicalName;
        this.removeAlsoDeleteOfficialFile = this.repository.GetOfficialFilePath(canonicalName) != null;
    }

    private void OnOnlineStatusNotice(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            this.statusNotice = message;
        }
    }

    private void DrawBottomStatusBar(int loadedPluginCount, IReadOnlyList<PluginTranslationInfo> infos)
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.Separator();

        var isHealthy = this.contextTracker.IsHealthy && !this.hookManager.HasUnhealthyHooks;
        var healthLabel = isHealthy ? "● 引擎正常" : "▲ Hook 异常";
        var healthColor = isHealthy ? EmeraldColor : AmberColor;

        var enabledCount = 0;
        if (this.configuration.GlobalEnabled)
        {
            for (var i = 0; i < infos.Count; i++)
            {
                if (infos[i].TranslatedEntries > 0 && !this.configuration.DisabledPlugins.Contains(infos[i].InternalName))
                {
                    enabledCount++;
                }
            }
        }

        var totalHits = this.hookManager.TotalTranslationHitCount;
        var healthHeader = isHealthy
            ? "所有核心 Hook 运行正常（点击打开诊断窗）"
            : "检测到 Hook 或上下文追踪异常（点击查看诊断详情）";
        var healthTooltip =
            $"{healthHeader}\n已发现插件：{loadedPluginCount}  |  启用汉化：{enabledCount}  |  译文命中：{totalHits:N0}";

        var indexSnap = this.onlineService.GetIndexSnapshot();
        var (indexLabel, indexColor) = FormatOnlineIndexBadge(indexSnap);
        var indexTooltip = BuildOnlineIndexTooltip(indexSnap);

        // Row 1: Compact status indicators (left) + Icon quick-actions (right), zero overlap
        var rowStartScreenX = ImGui.GetCursorScreenPos().X;
        var rowRightScreenX = rowStartScreenX + ImGui.GetContentRegionAvail().X;
        var iconBtnWidth = 26f * scale;
        var iconGap = 4f * scale;
        var rightButtonsTotalWidth = (iconBtnWidth * 3f) + (iconGap * 2f);

        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(healthColor, healthLabel);
        if (ImGui.IsItemClicked())
        {
            this.diagnosticWindow.Toggle();
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }

        SetItemTooltip(healthTooltip);

        ImGui.SameLine(0f, 6f * scale);
        ImGui.TextColored(MutedTextColor, "·");

        ImGui.SameLine(0f, 6f * scale);
        ImGui.TextColored(indexColor, indexLabel);
        if (ImGui.IsItemClicked() && !indexSnap.IsRefreshing)
        {
            this.onlineService.StartRefreshManifest(runAutoUpdates: true, userInitiated: true);
        }

        if (ImGui.IsItemHovered() && !indexSnap.IsRefreshing)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }

        SetItemTooltip($"{indexTooltip}\n（点击立即刷新在线索引）");

        ImGui.SameLine();
        var actionsStartX = MathF.Max(ImGui.GetCursorScreenPos().X + (8f * scale), rowRightScreenX - rightButtonsTotalWidth);
        ImGui.SetCursorScreenPos(new Vector2(actionsStartX, ImGui.GetCursorScreenPos().Y));

        ImGui.BeginDisabled(indexSnap.IsRefreshing);
        if (this.DrawThemedIconButton("###RefreshOnlineIndex", FontAwesomeIcon.CloudDownloadAlt, fixedWidth: iconBtnWidth))
        {
            this.onlineService.StartRefreshManifest(runAutoUpdates: true, userInitiated: true);
        }

        ImGui.EndDisabled();
        SetItemTooltip("手动刷新在线词库索引（并自动更新已开启自动更新的词库）");

        ImGui.SameLine(0f, iconGap);
        if (this.DrawThemedIconButton("###ReloadAllTranslations", FontAwesomeIcon.Sync, fixedWidth: iconBtnWidth))
        {
            this.repository.ReloadAll();
            this.contextTracker.SyncPlugins();
            this.statusNotice = "已重载全部翻译词典。";
        }

        SetItemTooltip("重载全部翻译词典");

        ImGui.SameLine(0f, iconGap);
        if (this.DrawThemedIconButton("###OpenDiagnosticWindow", FontAwesomeIcon.Stethoscope, fixedWidth: iconBtnWidth))
        {
            this.diagnosticWindow.Toggle();
        }

        SetItemTooltip("打开 / 关闭 Hook 与诊断独立窗口 (/mogdub diag)");

        // Row 2: Full-width clipped status notice strip (hover for full text)
        var rawNotice = string.IsNullOrEmpty(this.statusNotice) ? "莫古同传已就绪" : this.statusNotice;
        var availNoticeWidth = MathF.Max(60f * scale, ImGui.GetContentRegionAvail().X);
        var displayNotice = TruncateTextWithEllipsis(rawNotice, availNoticeWidth);
        ImGui.TextColored(MutedTextColor, displayNotice);
        if (!string.Equals(displayNotice, rawNotice, StringComparison.Ordinal))
        {
            SetItemTooltip(rawNotice);
        }
    }

    private void DrawRemoveConfirmModal()
    {
        if (string.IsNullOrWhiteSpace(this.pendingRemovePlugin))
        {
            return;
        }

        ImGui.OpenPopup("确认移除插件###ConfirmRemovePluginModal");
        var open = true;
        if (ImGui.BeginPopupModal("确认移除插件###ConfirmRemovePluginModal", ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            var target = this.pendingRemovePlugin;
            var hasOfficialFile = this.repository.GetOfficialFilePath(target) != null;
            var hasUserOverride = this.repository.GetPluginInfo(target)?.UserOverridePath != null;

            ImGui.TextUnformatted($"确定将 \"{target}\" 从管理列表中移除吗？");
            if (hasOfficialFile)
            {
                ImGui.Spacing();
                ImGui.Checkbox("同时删除已下载的在线词库文件###RemoveAlsoDeleteOfficial", ref this.removeAlsoDeleteOfficialFile);
            }

            ImGui.TextColored(
                MutedTextColor,
                hasUserOverride
                    ? "用户覆盖层（Translations 目录）的 JSON 文件不会被删除；若仍存在本地覆盖文件，卡片将继续显示。"
                    : hasOfficialFile && !this.removeAlsoDeleteOfficialFile
                        ? "未勾选删除在线词库时，OfficialTranslations 目录中的文件会被保留，卡片可能仍会显示。"
                        : "用户覆盖层（Translations 目录）的 JSON 文件不会被删除。");
            ImGui.Spacing();

            if (ImGui.Button("确认移除###ConfirmRemoveBtn", new Vector2(110f, 0f)))
            {
                this.configuration.ManagedPlugins.Remove(target);
                this.configuration.SetAutoUpdateEnabled(target, false);
                if (this.configuration.RecordingEnabled &&
                    string.Equals(this.configuration.RecordingTargetPlugin, target, StringComparison.OrdinalIgnoreCase))
                {
                    this.configuration.RecordingEnabled = false;
                    this.configuration.RecordingTargetPlugin = null;
                }

                this.onlineService.ClearPluginError(target);

                if (hasOfficialFile && this.removeAlsoDeleteOfficialFile)
                {
                    if (this.repository.DeleteOfficialTranslation(target, out var deleteError))
                    {
                        this.contextTracker.SyncPlugins();
                        this.statusNotice = $"已移除 {target} 并删除已下载的在线词库文件。";
                    }
                    else
                    {
                        this.statusNotice = string.IsNullOrWhiteSpace(deleteError)
                            ? $"已将 {target} 移出管理列表。"
                            : $"已移出 {target}，但删除在线词库失败：{deleteError}";
                    }
                }
                else
                {
                    this.statusNotice = $"已将 {target} 移出管理列表（磁盘文件已保留）。";
                }

                this.configuration.Save();
                this.pendingRemovePlugin = null;
                ImGui.CloseCurrentPopup();
            }

            ImGui.SameLine();
            if (ImGui.Button("取消###CancelRemoveBtn", new Vector2(90f, 0f)))
            {
                this.pendingRemovePlugin = null;
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }

        if (!open)
        {
            this.pendingRemovePlugin = null;
        }
    }

    private void ExportUntranslatedToDesktopAndSelect(string internalName, string pluginVersion)
    {
        try
        {
            var captured = this.recorder.GetCapturedEntries(internalName);
            var capturedPatterns = this.recorder.GetCapturedPatterns(internalName);
            var outputPath = this.repository.ExportUntranslatedToDesktop(
                internalName,
                pluginVersion,
                captured,
                out var exportedCount,
                capturedPatterns);

            if (exportedCount == 0 || string.IsNullOrWhiteSpace(outputPath))
            {
                this.statusNotice = $"{internalName} 当前没有未翻译词条，未生成文件。";
                return;
            }

            this.statusNotice = $"已导出 {exportedCount} 条未翻译词条到桌面：{Path.GetFileName(outputPath)}";
            SelectFileInExplorerOrOpenDesktop(outputPath);
        }
        catch (Exception ex)
        {
            this.log.Warning($"[MogDub] 导出 {internalName} 未翻译词条失败: {ex.Message}");
            this.statusNotice = $"导出未翻译词条失败：{ex.Message}";
        }
    }

    private void ExportReleaseAndOpenFolder(string internalName, string pluginVersion)
    {
        try
        {
            var result = this.repository.ExportForRelease(internalName, pluginVersion, includeUntranslated: false);
            this.statusNotice = result.Message;
            if (result.Success)
            {
                OpenFolderInExplorer(this.repository.ReleaseExportDirectory);
            }
        }
        catch (Exception ex)
        {
            this.log.Warning($"[MogDub] 发版导出 {internalName} 失败: {ex.Message}");
            this.statusNotice = $"发版导出失败：{ex.Message}";
        }
    }

    private void StartStaticScanForPlugin(string internalName, string effectiveVersion)
    {
        if (!this.activeStaticScans.TryAdd(internalName, 0))
        {
            return;
        }

        this.statusNotice = $"正在静态扫描 {internalName} 的插件程序集...";

        _ = Task.Run(() =>
        {
            try
            {
                if (!this.contextTracker.TryGetPluginAssemblyPath(internalName, out var dllPath) ||
                    string.IsNullOrWhiteSpace(dllPath))
                {
                    this.statusNotice = $"静态扫描失败：未能定位 {internalName} 的已加载 DLL（请确认目标插件已启用加载）。";
                    return;
                }

                var scanResult = StaticIlScanner.ScanPlugin(internalName, dllPath, msg => this.log.Warning(msg));
                if (!scanResult.Success)
                {
                    this.statusNotice = scanResult.Message;
                    return;
                }

                var mergeResult = this.repository.MergeStaticScanToUserOverride(
                    internalName,
                    effectiveVersion,
                    scanResult.Entries,
                    scanResult.Patterns);

                if (mergeResult.Success)
                {
                    this.contextTracker.SyncPlugins();
                    this.log.Information(
                        $"[MogDub] 静态扫描 {internalName} 完成: Assemblies={scanResult.ScannedAssemblyCount}, " +
                        $"Methods={scanResult.ScannedMethodCount}, FoundEntries={scanResult.Entries.Count}, " +
                        $"FoundPatterns={scanResult.Patterns.Count}, AddedEntries={mergeResult.AddedEntries}, " +
                        $"AddedPatterns={mergeResult.AddedPatterns}");
                }

                this.statusNotice = mergeResult.Message;
            }
            catch (Exception ex)
            {
                this.log.Warning($"[MogDub] 静态扫描 {internalName} 异常: {ex.Message}");
                this.statusNotice = $"静态扫描异常：{ex.Message}";
            }
            finally
            {
                this.activeStaticScans.TryRemove(internalName, out _);
            }
        });
    }

    private void StartImportJsonForPlugin(string internalName)
    {
        if (Interlocked.CompareExchange(ref this.importDialogActive, 1, 0) != 0)
        {
            return;
        }

        this.statusNotice = $"正在为 {internalName} 打开文件选择框...";

        _ = Task.Run(async () =>
        {
            try
            {
                var initialDir = TranslationRepository.GetDefaultExportDirectory();
                var selectedPath = await NativeFileDialog
                    .PickJsonFileAsync($"选择 {internalName} 的翻译 JSON 文件", initialDir)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(selectedPath))
                {
                    this.statusNotice = $"已取消 {internalName} 的 JSON 导入。";
                    return;
                }

                var result = this.repository.ImportAndMergeJson(internalName, selectedPath);
                if (result.Success)
                {
                    if (result.ImportedTranslatedKeys is { Count: > 0 })
                    {
                        this.recorder.RemoveEntries(internalName, result.ImportedTranslatedKeys);
                    }

                    this.contextTracker.SyncPlugins();
                }

                this.statusNotice = result.Message;
            }
            catch (Exception ex)
            {
                this.log.Warning($"[MogDub] 导入 {internalName} JSON 失败: {ex.Message}");
                this.statusNotice = $"导入异常：{ex.Message}";
            }
            finally
            {
                Volatile.Write(ref this.importDialogActive, 0);
            }
        });
    }

    private static bool DrawCapsuleToggle(string id, ref bool value)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var width = 36f * scale;
        var height = 20f * scale;
        var frameHeight = ImGui.GetFrameHeight();
        var offsetY = MathF.Max(0f, (frameHeight - height) * 0.5f);

        var startPos = ImGui.GetCursorScreenPos();
        var topLeft = new Vector2(startPos.X, startPos.Y + offsetY);
        var bottomRight = new Vector2(topLeft.X + width, topLeft.Y + height);

        ImGui.SetCursorScreenPos(topLeft);
        var clicked = ImGui.InvisibleButton(id, new Vector2(width, height));
        if (clicked)
        {
            value = !value;
        }

        var hovered = ImGui.IsItemHovered();
        var drawList = ImGui.GetWindowDrawList();
        var rounding = height * 0.5f;

        var trackColor = value
            ? (hovered ? CapsuleOnHoverColor : EmeraldColor)
            : (hovered ? CapsuleOffHoverBgColor : CapsuleOffBgColor);

        drawList.AddRectFilled(
            topLeft,
            bottomRight,
            ImGui.ColorConvertFloat4ToU32(trackColor),
            rounding);

        if (!value)
        {
            drawList.AddRect(
                topLeft,
                bottomRight,
                ImGui.ColorConvertFloat4ToU32(CapsuleBorderColor),
                rounding,
                ImDrawFlags.None,
                1.0f * scale);
        }

        var knobPadding = 2.5f * scale;
        var knobRadius = (height * 0.5f) - knobPadding;
        var knobX = value
            ? bottomRight.X - knobPadding - knobRadius
            : topLeft.X + knobPadding + knobRadius;
        var knobY = topLeft.Y + (height * 0.5f);

        drawList.AddCircleFilled(
            new Vector2(knobX, knobY),
            knobRadius,
            ImGui.ColorConvertFloat4ToU32(CapsuleKnobColor));

        ImGui.SetCursorScreenPos(startPos);
        ImGui.Dummy(new Vector2(width, frameHeight));
        return clicked;
    }

    private bool DrawThemedIconButton(string id, FontAwesomeIcon icon, bool isRecordingAlert = false, float fixedWidth = 0f)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var itemId = ImGui.GetID(id);
        var wasHovered = this.hoveredIconIds.Contains(itemId);

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 5f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f * scale);
        ImGui.PushStyleColor(ImGuiCol.Border, IconBtnBorderColor);

        if (isRecordingAlert)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, RecordButtonColor);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, RecordButtonHoverColor);
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, RecordButtonActiveColor);
            ImGui.PushStyleColor(ImGuiCol.Text, IconGlyphHoverColor);
        }
        else
        {
            ImGui.PushStyleColor(ImGuiCol.Button, IconBtnBgColor);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, IconBtnHoverBgColor);
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, IconBtnActiveBgColor);
            ImGui.PushStyleColor(ImGuiCol.Text, wasHovered ? IconGlyphHoverColor : IconGlyphDefaultColor);
        }

        bool clicked;
        if (fixedWidth > 0f)
        {
            var iconStr = icon.ToIconString();
            var frameHeight = ImGui.GetFrameHeight();
            clicked = ImGui.Button(id, new Vector2(fixedWidth, frameHeight));

            var rectMin = ImGui.GetItemRectMin();
            var rectMax = ImGui.GetItemRectMax();
            var hoveredNow = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
            var glyphColor = isRecordingAlert || hoveredNow ? IconGlyphHoverColor : IconGlyphDefaultColor;

            ImGui.PushFont(UiBuilder.IconFont);
            var iconSize = ImGui.CalcTextSize(iconStr);
            var iconPos = new Vector2(
                rectMin.X + ((rectMax.X - rectMin.X) - iconSize.X) * 0.5f,
                rectMin.Y + ((rectMax.Y - rectMin.Y) - iconSize.Y) * 0.5f);
            ImGui.GetWindowDrawList().AddText(
                UiBuilder.IconFont,
                ImGui.GetFontSize(),
                iconPos,
                ImGui.ColorConvertFloat4ToU32(glyphColor),
                iconStr);
            ImGui.PopFont();
        }
        else
        {
            clicked = ImGuiComponents.IconButton(id, icon);
        }

        ImGui.PopStyleColor(5);
        ImGui.PopStyleVar(2);

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            this.hoveredIconIds.Add(itemId);
        }
        else
        {
            this.hoveredIconIds.Remove(itemId);
        }

        return clicked;
    }

    private bool DrawThemedIconTextButton(string id, FontAwesomeIcon icon, string label, bool isRecordingAlert = false)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var itemId = ImGui.GetID(id);
        var wasHovered = this.hoveredIconIds.Contains(itemId);

        var iconStr = icon.ToIconString();
        ImGui.PushFont(UiBuilder.IconFont);
        var iconSize = ImGui.CalcTextSize(iconStr);
        var iconFontSize = ImGui.GetFontSize();
        ImGui.PopFont();

        var textSize = ImGui.CalcTextSize(label);
        var textFont = ImGui.GetFont();
        var textFontSize = ImGui.GetFontSize();

        var padX = 6f * scale;
        var iconGap = 4f * scale;
        var frameHeight = ImGui.GetFrameHeight();
        var buttonWidth = padX + iconSize.X + iconGap + textSize.X + padX;

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 5f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f * scale);
        ImGui.PushStyleColor(ImGuiCol.Border, IconBtnBorderColor);

        if (isRecordingAlert)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, RecordButtonColor);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, RecordButtonHoverColor);
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, RecordButtonActiveColor);
        }
        else
        {
            ImGui.PushStyleColor(ImGuiCol.Button, IconBtnBgColor);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, IconBtnHoverBgColor);
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, IconBtnActiveBgColor);
        }

        var clicked = ImGui.Button(id, new Vector2(buttonWidth, frameHeight));
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var hoveredNow = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);

        ImGui.PopStyleColor(4);
        ImGui.PopStyleVar(2);

        if (hoveredNow)
        {
            this.hoveredIconIds.Add(itemId);
        }
        else
        {
            this.hoveredIconIds.Remove(itemId);
        }

        var contentColor = (isRecordingAlert || wasHovered || hoveredNow)
            ? IconGlyphHoverColor
            : IconGlyphDefaultColor;
        var colU32 = ImGui.ColorConvertFloat4ToU32(contentColor);
        var drawList = ImGui.GetWindowDrawList();
        var rectHeight = rectMax.Y - rectMin.Y;

        var iconPos = new Vector2(rectMin.X + padX, rectMin.Y + (rectHeight - iconSize.Y) * 0.5f);
        var textPos = new Vector2(iconPos.X + iconSize.X + iconGap, rectMin.Y + (rectHeight - textSize.Y) * 0.5f);

        drawList.AddText(UiBuilder.IconFont, iconFontSize, iconPos, colU32, iconStr);
        drawList.AddText(textFont, textFontSize, textPos, colU32, label);

        return clicked;
    }

    private static bool DrawPopupIconMenuItem(string id, FontAwesomeIcon icon, string label, bool isDanger = false)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var iconStr = icon.ToIconString();
        ImGui.PushFont(UiBuilder.IconFont);
        var iconSize = ImGui.CalcTextSize(iconStr);
        var iconFontSize = ImGui.GetFontSize();
        ImGui.PopFont();

        var textSize = ImGui.CalcTextSize(label);
        var textFont = ImGui.GetFont();
        var textFontSize = ImGui.GetFontSize();

        var padX = 6f * scale;
        var iconSlotWidth = 18f * scale;
        var iconGap = 6f * scale;
        var rowHeight = MathF.Max(ImGui.GetTextLineHeightWithSpacing(), iconSize.Y + (4f * scale));
        var minWidth = MathF.Max(168f * scale, padX + iconSlotWidth + iconGap + textSize.X + padX);

        var clicked = ImGui.Selectable(id, false, ImGuiSelectableFlags.None, new Vector2(minWidth, rowHeight));
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var hovered = ImGui.IsItemHovered();

        var color = isDanger
            ? DangerTextColor
            : hovered
                ? IconGlyphHoverColor
                : IconGlyphDefaultColor;
        var colU32 = ImGui.ColorConvertFloat4ToU32(color);
        var drawList = ImGui.GetWindowDrawList();
        var rectHeight = rectMax.Y - rectMin.Y;

        var iconPos = new Vector2(
            rectMin.X + padX + (iconSlotWidth - iconSize.X) * 0.5f,
            rectMin.Y + (rectHeight - iconSize.Y) * 0.5f);
        var textPos = new Vector2(
            rectMin.X + padX + iconSlotWidth + iconGap,
            rectMin.Y + (rectHeight - textSize.Y) * 0.5f);

        drawList.AddText(UiBuilder.IconFont, iconFontSize, iconPos, colU32, iconStr);
        drawList.AddText(textFont, textFontSize, textPos, colU32, label);

        return clicked;
    }

    private static void SelectFileInExplorerOrOpenDesktop(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{filePath}\"",
                    UseShellExecute = true,
                });
                return;
            }
        }
        catch
        {
            // Fall back to opening the desktop directory
        }

        OpenFolderInExplorer(Path.GetDirectoryName(filePath) ?? TranslationRepository.GetDefaultExportDirectory());
    }

    private static void SetItemTooltip(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            ImGui.BeginTooltip();
            ImGui.PushTextWrapPos(380f * ImGuiHelpers.GlobalScale);
            ImGui.TextUnformatted(text);
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }
    }

    private static void OpenFolderInExplorer(string directoryPath)
    {
        try
        {
            if (Directory.Exists(directoryPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = directoryPath,
                    UseShellExecute = true,
                });
            }
        }
        catch
        {
            // Ignore shell open failure
        }
    }

    private void DrawBundledUpdateBanner(string canonicalName, float contentRightScreenX)
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(AmberColor, "▲ 在线词库已更新");

        const string adoptLabel = "采用新版";
        const string cleanLabel = "清洗留差量";
        const string ignoreLabel = "忽略";

        var padX = 12f * scale;
        var gap = 4f * scale;
        var buttonsTotalWidth =
            (ImGui.CalcTextSize(adoptLabel).X + padX) +
            (ImGui.CalcTextSize(cleanLabel).X + padX) +
            (ImGui.CalcTextSize(ignoreLabel).X + padX) +
            (gap * 2f);

        if (ImGui.GetItemRectMax().X + (8f * scale) + buttonsTotalWidth <= contentRightScreenX)
        {
            ImGui.SameLine(0f, 8f * scale);
        }

        if (DrawCompactActionButton($"{adoptLabel}###AdoptBundled_{canonicalName}", accent: true))
        {
            var result = this.repository.AdoptBundledAndArchiveUserOverride(canonicalName);
            if (result.Success)
            {
                this.contextTracker.SyncPlugins();
            }

            this.statusNotice = result.Message;
        }

        SetItemTooltip("采用新版在线词库，并将当前本地覆盖文件备份归档至 Translations/_backup 目录");

        ImGui.SameLine(0f, gap);
        if (DrawCompactActionButton($"{cleanLabel}###CleanDelta_{canonicalName}"))
        {
            var result = this.repository.CleanUserOverrideAgainstBundled(canonicalName);
            if (result.Success)
            {
                this.contextTracker.SyncPlugins();
            }

            this.statusNotice = result.Message;
        }

        SetItemTooltip("先备份本地文件至 _backup，再剔除与新版在线词库重复/被规则覆盖的词条，仅保留个人差量修改");

        ImGui.SameLine(0f, gap);
        if (DrawCompactActionButton($"{ignoreLabel}###AckBundled_{canonicalName}"))
        {
            var result = this.repository.AcknowledgeBundledUpdate(canonicalName);
            if (result.Success)
            {
                this.contextTracker.SyncPlugins();
            }

            this.statusNotice = result.Message;
        }

        SetItemTooltip("忽略本次在线词库更新提示（下次在线词库更新时仍会提醒）");
    }

    private void DrawPriorityModeDropdown(
        string canonicalName,
        TranslationPriorityMode currentMode,
        float contentRightScreenX)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var modeLabel = FormatPriorityModeLabel(currentMode);
        var buttonText = $"策略: {modeLabel}";

        var iconStr = FontAwesomeIcon.CaretDown.ToIconString();
        ImGui.PushFont(UiBuilder.IconFont);
        var iconSize = ImGui.CalcTextSize(iconStr);
        var iconFontSize = ImGui.GetFontSize();
        ImGui.PopFont();

        var textSize = ImGui.CalcTextSize(buttonText);
        var textFont = ImGui.GetFont();
        var textFontSize = ImGui.GetFontSize();

        var padX = 8f * scale;
        var padY = 2f * scale;
        var iconGap = 6f * scale;
        var btnWidth = padX + textSize.X + iconGap + iconSize.X + padX;
        var btnHeight = MathF.Max(textSize.Y, iconSize.Y) + (padY * 2f);

        var sameLineX = ImGui.GetItemRectMax().X + (8f * scale);
        if (sameLineX + btnWidth <= contentRightScreenX)
        {
            ImGui.SameLine();
            ImGui.SetCursorScreenPos(new Vector2(contentRightScreenX - btnWidth, ImGui.GetItemRectMin().Y - padY));
        }

        var btnId = $"###PriorityDropdown_{canonicalName}";
        var itemId = ImGui.GetID(btnId);
        var wasHovered = this.hoveredIconIds.Contains(itemId);

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 5f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f * scale);
        ImGui.PushStyleColor(ImGuiCol.Border, IconBtnBorderColor);
        ImGui.PushStyleColor(ImGuiCol.Button, IconBtnBgColor);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, IconBtnHoverBgColor);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, IconBtnActiveBgColor);

        var clicked = ImGui.Button(btnId, new Vector2(btnWidth, btnHeight));
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var hoveredNow = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);

        ImGui.PopStyleColor(4);
        ImGui.PopStyleVar(2);

        if (hoveredNow)
        {
            this.hoveredIconIds.Add(itemId);
        }
        else
        {
            this.hoveredIconIds.Remove(itemId);
        }

        var contentColor = (wasHovered || hoveredNow) ? IconGlyphHoverColor : IconGlyphDefaultColor;
        var colU32 = ImGui.ColorConvertFloat4ToU32(contentColor);
        var drawList = ImGui.GetWindowDrawList();
        var rectHeight = rectMax.Y - rectMin.Y;

        var textPos = new Vector2(rectMin.X + padX, rectMin.Y + (rectHeight - textSize.Y) * 0.5f);
        var iconPos = new Vector2(textPos.X + textSize.X + iconGap, rectMin.Y + (rectHeight - iconSize.Y) * 0.5f);

        drawList.AddText(textFont, textFontSize, textPos, colU32, buttonText);
        drawList.AddText(UiBuilder.IconFont, iconFontSize, iconPos, colU32, iconStr);

        var popupId = $"##priority_menu_{canonicalName}";
        if (clicked)
        {
            ImGui.OpenPopup(popupId);
        }

        SetItemTooltip($"点击切换 {canonicalName} 的译文来源优先级（当前：{modeLabel}）");

        if (ImGui.BeginPopup(popupId))
        {
            this.DrawPriorityMenuOption(
                canonicalName,
                TranslationPriorityMode.BundledFirst,
                currentMode,
                "在线优先",
                "默认策略：在线词库非空译文优先，本地仅补充缺失或未译词条");

            this.DrawPriorityMenuOption(
                canonicalName,
                TranslationPriorityMode.LocalFirst,
                currentMode,
                "本地优先",
                "译制调试策略：本地非空译文优先覆盖在线词库，在线词库补充本地缺失词条");

            this.DrawPriorityMenuOption(
                canonicalName,
                TranslationPriorityMode.BundledOnly,
                currentMode,
                "仅用在线",
                "仅加载在线词库，暂时忽略本地覆盖文件（不会删除磁盘文件）");

            ImGui.EndPopup();
        }
    }

    private void DrawPriorityMenuOption(
        string canonicalName,
        TranslationPriorityMode targetMode,
        TranslationPriorityMode currentMode,
        string label,
        string tooltip)
    {
        var isSelected = currentMode == targetMode;
        if (ImGui.Selectable($"{label}###PriorityOpt_{targetMode}_{canonicalName}", isSelected))
        {
            if (!isSelected)
            {
                this.configuration.SetPriorityMode(canonicalName, targetMode);
                this.configuration.Save();
                this.repository.ReloadPlugin(canonicalName);
                this.contextTracker.SyncPlugins();
                this.statusNotice = $"已将 {canonicalName} 的来源策略切换为「{label}」。";
            }

            ImGui.CloseCurrentPopup();
        }

        SetItemTooltip(tooltip);
    }

    private static string FormatPriorityModeLabel(TranslationPriorityMode mode)
        => mode switch
        {
            TranslationPriorityMode.LocalFirst => "本地优先",
            TranslationPriorityMode.BundledOnly => "仅用在线",
            _ => "在线优先",
        };

    private static bool DrawCompactActionButton(string id, bool accent = false)
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(6f * scale, 2f * scale));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f * scale);
        ImGui.PushStyleColor(ImGuiCol.Border, accent ? AmberColor : IconBtnBorderColor);
        ImGui.PushStyleColor(ImGuiCol.Button, accent ? ModeActiveColor : IconBtnBgColor);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, accent ? ModeActiveHoverColor : IconBtnHoverBgColor);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, accent ? ModeActiveColor : IconBtnActiveBgColor);

        var clicked = ImGui.Button(id);

        ImGui.PopStyleColor(4);
        ImGui.PopStyleVar(3);
        return clicked;
    }

    private static string FormatSourceLabel(TranslationSource source)
        => source switch
        {
            TranslationSource.Bundled => "在线",
            TranslationSource.UserOverride => "用户覆盖",
            TranslationSource.Merged => "已合并",
            _ => "未加载",
        };

    private static (string Label, Vector4 Color) FormatOnlineIndexBadge(OnlineIndexSnapshot snap)
    {
        if (snap.IsRefreshing)
        {
            return ("● 索引刷新中...", SourceBadgeColor);
        }

        return snap.Status switch
        {
            OnlineIndexStatus.Ready => ($"● 在线词库 ({snap.PackCount})", EmeraldColor),
            OnlineIndexStatus.OfflineCache => ($"● 缓存 ({snap.PackCount})", AmberColor),
            OnlineIndexStatus.Error => ("▲ 索引失败", DangerTextColor),
            _ => ("● 未加载", MutedTextColor),
        };
    }

    private static string BuildOnlineIndexTooltip(OnlineIndexSnapshot snap)
    {
        var statusText = snap.IsRefreshing
            ? "正在拉取最新索引..."
            : snap.Status switch
            {
                OnlineIndexStatus.Ready => $"在线索引就绪（来源：{snap.LastSourceLabel}）",
                OnlineIndexStatus.OfflineCache => $"使用本地缓存索引（来源：{snap.LastSourceLabel}）",
                OnlineIndexStatus.Error => "在线索引拉取失败",
                _ => "尚未加载在线索引",
            };

        var refreshedText = snap.LastRefreshedUtc.HasValue
            ? snap.LastRefreshedUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
            : "尚未刷新";

        var baseInfo = $"{statusText}\n可用在线词库：{snap.PackCount} 个  |  上次刷新：{refreshedText}";
        return string.IsNullOrWhiteSpace(snap.LastError)
            ? baseInfo
            : $"{baseInfo}\n最近错误：{snap.LastError}";
    }

    private static string FormatRemoteVersion(string? version)
    {
        return string.IsNullOrWhiteSpace(version) ? "未记录" : FormatVersionDisplay(version);
    }

    private static string FormatByteSize(long sizeBytes)
    {
        if (sizeBytes < 1024)
        {
            return $"{sizeBytes} B";
        }

        if (sizeBytes < 1024 * 1024)
        {
            return $"{sizeBytes / 1024.0:F1} KiB";
        }

        return $"{sizeBytes / (1024.0 * 1024.0):F2} MiB";
    }

    private static string FormatUtcToLocalDisplay(string? isoUtc)
    {
        if (string.IsNullOrWhiteSpace(isoUtc))
        {
            return "未知";
        }

        return DateTimeOffset.TryParse(isoUtc, out var dto)
            ? dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : isoUtc;
    }

    private static string TruncateTextWithEllipsis(string text, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 0f)
        {
            return string.Empty;
        }

        if (ImGui.CalcTextSize(text).X <= maxWidth)
        {
            return text;
        }

        const string ellipsis = "...";
        var ellipsisWidth = ImGui.CalcTextSize(ellipsis).X;
        if (ellipsisWidth >= maxWidth)
        {
            return ellipsis;
        }

        var budget = maxWidth - ellipsisWidth;
        var low = 0;
        var high = text.Length;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (ImGui.CalcTextSize(text.AsSpan(0, mid)).X <= budget)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        return low <= 0 ? ellipsis : string.Concat(text.AsSpan(0, low), ellipsis);
    }

    private static string FormatVersionDisplay(string version)
    {
        var trimmed = version.Trim();
        return trimmed.StartsWith('v') || trimmed.StartsWith('V') ? trimmed : $"v{trimmed}";
    }

    private static bool AreVersionsEquivalent(string versionA, string versionB)
    {
        var a = versionA.Trim().TrimStart('v', 'V');
        var b = versionB.Trim().TrimStart('v', 'V');

        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Version.TryParse(a, out var parsedA) && Version.TryParse(b, out var parsedB))
        {
            return parsedA.Major == parsedB.Major &&
                   parsedA.Minor == parsedB.Minor &&
                   Math.Max(0, parsedA.Build) == Math.Max(0, parsedB.Build) &&
                   Math.Max(0, parsedA.Revision) == Math.Max(0, parsedB.Revision);
        }

        return false;
    }

    public void Dispose()
    {
        this.onlineService.StatusNoticeReceived -= this.OnOnlineStatusNotice;
    }
}
