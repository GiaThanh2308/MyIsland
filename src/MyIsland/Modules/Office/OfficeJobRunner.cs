using System.Diagnostics;
using System.Windows.Threading;
using MyIsland.Core;

namespace MyIsland.Modules.Office;

public sealed class OfficeBatchOptions
{
    public bool PreferExternalOffice { get; set; } = true;
    public ImagePdfPageSize ImagePdfPageSize { get; set; } = ImagePdfPageSize.FitImage;
    public double ImagePdfMarginPt { get; set; } = 18;
    public bool PdfToImagesUseJpg { get; set; }
    public int PdfToImagesDpi { get; set; } = 200;
    public string PdfToImagesPageRange { get; set; } = "";
    public bool PdfToWordEmbedScanImages { get; set; } = true;
    public bool PdfToWordAllPagesAsImages { get; set; }
    public PdfSplitMode SplitMode { get; set; } = PdfSplitMode.CustomRanges;
    public string SplitCustomRanges { get; set; } = "1";
    public int SplitEveryNPages { get; set; } = 1;
    public bool SplitCombineCustomRanges { get; set; }
    public PdfCompressionLevel PdfCompression { get; set; } = PdfCompressionLevel.Balanced;
    public ImageTargetFormat ImageFormat { get; set; } = ImageTargetFormat.Webp;
    public int ImageQuality { get; set; } = 82;
    public int? ImageMaxWidth { get; set; }
    public int? ImageMaxHeight { get; set; }
    public bool ImageKeepExif { get; set; }
    public bool WordInsertPageBreak { get; set; } = true;
    public ExcelMergeMode ExcelMergeMode { get; set; } = ExcelMergeMode.SeparateSheets;
    public bool ExcelKeepFirstHeaderOnly { get; set; } = true;
}

/// <summary>
/// Asynchronous background job runner for all 14 offline Office tools:
/// - Executes batch work off the UI thread via <see cref="Task.Run"/>
/// - Reports per-file progress (<c>current / total</c>, <c>%</c>)
/// - Supports immediate cancellation via <see cref="CancellationToken"/>
/// - Triggers <c>OfficeGlance</c> for 5 seconds on completion (pauses timer on island hover).
/// </summary>
public sealed class OfficeJobRunner : IDisposable
{
    const int GlanceDurationMs = 5000;

    readonly ModuleContext? _ctx;
    readonly OfficeState _state;
    readonly OfficeSettings _settings;
    readonly Action<Action> _ui;
    readonly object _ctsLock = new();

    CancellationTokenSource? _activeCts;
    DispatcherTimer? _glanceTimer;
    long _glanceDeadlineMs;
    long _glanceRemainingMs;
    bool _glancePaused;
    bool _disposed;

    public OfficeJobRunner(ModuleContext ctx, OfficeState state, OfficeSettings settings)
    {
        _ctx = ctx;
        _state = state;
        _settings = settings;
        _ui = a => ctx.Bus.Run(a);
        ctx.Shell.IslandHoverChanged += OnIslandHoverChanged;
    }

    /// <summary>Unit-test constructor allowing headless execution without shell UI.</summary>
    internal OfficeJobRunner(OfficeState state, OfficeSettings settings, Action<Action>? runOnUi = null)
    {
        _state = state;
        _settings = settings;
        _ui = runOnUi ?? (a => a());
    }

    public async Task<IReadOnlyList<OfficeResultRow>> RunBatchAsync(
        OfficeToolId toolId,
        IReadOnlyList<OfficeQueueItem> queueItems,
        OfficeBatchOptions options,
        string? overrideOutputDir = null)
    {
        if (queueItems.Count == 0)
            return [];

        CancellationTokenSource cts;
        lock (_ctsLock)
        {
            if (_state.IsRunning)
                throw new InvalidOperationException("Đang có tác vụ Office khác chạy nền.");
            _activeCts?.Dispose();
            cts = new CancellationTokenSource();
            _activeCts = cts;
        }

        var ct = cts.Token;
        var descriptor = OfficeToolRegistry.Get(toolId);
        var items = queueItems.ToList();
        var forbiddenPaths = new HashSet<string>(
            items.Select(i => Path.GetFullPath(i.FullPath)),
            StringComparer.OrdinalIgnoreCase);

        _ui(() =>
        {
            _state.IsRunning = true;
            _state.HasError = false;
            _state.StatusMessage = $"Đang xử lý {items.Count} tệp...";
            _state.ProgressPercent = 0;
            _state.ProgressSummary = $"0/{items.Count} · 0%";
            _state.PillProgressText = "Office · 0%";
            _state.Results.Clear();
            _state.HasResults = false;
        });

        var results = new List<OfficeResultRow>();
        bool cancelled = false;

        try
        {
            await Task.Run(async () =>
            {
                string ResolveDirFor(string sampleInput) =>
                    !string.IsNullOrWhiteSpace(overrideOutputDir)
                        ? Path.GetFullPath(overrideOutputDir)
                        : OfficeOutputPaths.ResolveOutputDir(_settings, sampleInput);

                void Report(int current, int total, string fileName)
                {
                    int pct = total > 0 ? Math.Clamp((int)Math.Round(current * 100.0 / total), 0, 100) : 0;
                    _ui(() =>
                    {
                        _state.ProgressPercent = pct;
                        _state.ProgressSummary = $"{current}/{total} · {pct}% · {fileName}";
                        _state.PillProgressText = $"Office · {pct}%";
                    });
                }

                // Multi-input -> single output tools
                if (toolId is OfficeToolId.ImagesToPdf or OfficeToolId.PdfMerge or OfficeToolId.WordMerge or OfficeToolId.ExcelMerge)
                {
                    var dir = ResolveDirFor(items[0].FullPath);
                    var paths = items.Select(i => i.FullPath).ToList();
                    OfficeResultRow row = toolId switch
                    {
                        OfficeToolId.ImagesToPdf => OfficeConvertEngine.ImagesToPdf(
                            paths,
                            dir,
                            new ImagesToPdfOptions(options.ImagePdfPageSize, options.ImagePdfMarginPt),
                            forbiddenPaths,
                            ct,
                            Report),
                        OfficeToolId.PdfMerge => PdfToolsEngine.MergePdfs(
                            items.Select(i => new PdfMergeInput(i.FullPath, i.PageRange)).ToList(),
                            dir,
                            forbiddenPaths,
                            ct,
                            Report),
                        OfficeToolId.WordMerge => OfficeDocMergeEngine.MergeWordDocuments(
                            paths,
                            dir,
                            new WordMergeOptions(options.WordInsertPageBreak),
                            forbiddenPaths,
                            ct,
                            Report),
                        OfficeToolId.ExcelMerge => OfficeDocMergeEngine.MergeExcelWorkbooks(
                            paths,
                            dir,
                            new ExcelMergeOptions(options.ExcelMergeMode, options.ExcelKeepFirstHeaderOnly),
                            forbiddenPaths,
                            ct,
                            Report),
                        _ => throw new NotSupportedException(),
                    };
                    results.Add(row);
                    Report(items.Count, items.Count, row.DisplayName);
                }
                else
                {
                    // Per-file batch tools
                    for (int i = 0; i < items.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var item = items[i];
                        Report(i, items.Count, item.FileName);
                        var dir = ResolveDirFor(item.FullPath);

                        try
                        {
                            OfficeResultRow row = toolId switch
                            {
                                OfficeToolId.ToPdf => OfficeConvertEngine.ConvertToPdf(
                                    item.FullPath, dir, new ToPdfOptions(options.PreferExternalOffice), forbiddenPaths, ct),
                                OfficeToolId.PdfToImages => await OfficeConvertEngine.PdfToImagesAsync(
                                    item.FullPath, dir,
                                    new PdfToImagesOptions(options.PdfToImagesUseJpg, options.PdfToImagesDpi, options.PdfToImagesPageRange),
                                    forbiddenPaths, ct).ConfigureAwait(false),
                                OfficeToolId.PdfToWord => await OfficeConvertEngine.PdfToWordAsync(
                                    item.FullPath, dir,
                                    new PdfToWordOptions(options.PdfToWordEmbedScanImages, options.PdfToWordAllPagesAsImages),
                                    forbiddenPaths, ct).ConfigureAwait(false),
                                OfficeToolId.PdfSplit => PdfToolsEngine.SplitPdf(
                                    item.FullPath, dir,
                                    new PdfSplitOptions(options.SplitMode, options.SplitCustomRanges, options.SplitEveryNPages, options.SplitCombineCustomRanges),
                                    forbiddenPaths, ct),
                                OfficeToolId.PdfCompress => PdfToolsEngine.CompressPdf(
                                    item.FullPath, dir,
                                    new PdfCompressOptions(options.PdfCompression),
                                    forbiddenPaths, ct),
                                OfficeToolId.ImageConvert => ImageToolsEngine.ConvertImage(
                                    item.FullPath, dir,
                                    new ImageConvertOptions(options.ImageFormat, options.ImageQuality),
                                    forbiddenPaths, ct),
                                OfficeToolId.ImageCompress => ImageToolsEngine.CompressImage(
                                    item.FullPath, dir,
                                    new ImageCompressOptions(options.ImageQuality, options.ImageMaxWidth, options.ImageMaxHeight, options.ImageKeepExif),
                                    forbiddenPaths, ct),
                                _ => throw new NotSupportedException($"Công cụ {toolId} chạy qua cửa sổ Workspace."),
                            };
                            results.Add(row);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            results.Add(new OfficeResultRow(
                                item.FileName,
                                "",
                                [],
                                item.SizeBytes,
                                0,
                                Succeeded: false,
                                DetailText: ex.Message,
                                ErrorMessage: ex.Message));
                        }

                        Report(i + 1, items.Count, item.FileName);
                    }
                }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Office batch job '{toolId}' failed", ex);
            if (results.Count == 0)
            {
                results.Add(new OfficeResultRow(
                    descriptor.Title,
                    "",
                    [],
                    0,
                    0,
                    Succeeded: false,
                    DetailText: ex.Message,
                    ErrorMessage: ex.Message));
            }
        }
        finally
        {
            lock (_ctsLock)
            {
                if (ReferenceEquals(_activeCts, cts))
                    _activeCts = null;
                cts.Dispose();
            }
        }

        _ui(() =>
        {
            _state.IsRunning = false;
            _state.Results.Clear();
            foreach (var r in results) _state.Results.Add(r);
            _state.HasResults = results.Count > 0;

            var okRows = results.Where(r => r.Succeeded).ToList();
            if (cancelled)
            {
                _state.HasError = false;
                _state.StatusMessage = okRows.Count > 0
                    ? $"Đã hủy tác vụ · hoàn thành {okRows.Count} tệp trước khi dừng."
                    : "Đã hủy tác vụ.";
                _state.ProgressSummary = "Đã hủy";
                return;
            }

            if (okRows.Count > 0)
            {
                _state.HasError = results.Any(r => !r.Succeeded);
                _state.ProgressPercent = 100;
                _state.ProgressSummary = $"{okRows.Count}/{results.Count} hoàn thành · 100%";
                _state.StatusMessage = $"Hoàn tất {descriptor.Title}: {okRows.Count} kết quả.";
                TriggerCompletionGlance(descriptor, okRows);

                if (_settings.AutoOpenOutputFolder && _ctx is { Diagnostic: false })
                    OpenFolderFor(okRows[0].PrimaryOutputPath);
            }
            else
            {
                _state.HasError = true;
                _state.StatusMessage = results.FirstOrDefault()?.ErrorMessage ?? "Xử lý thất bại.";
            }
        });

        return results;
    }

    public void NotifyWorkspaceSaved(OfficeToolId toolId, OfficeResultRow row)
    {
        var descriptor = OfficeToolRegistry.Get(toolId);
        _ui(() =>
        {
            _state.Results.Insert(0, row);
            _state.HasResults = true;
            _state.HasError = false;
            _state.StatusMessage = $"Đã lưu {row.DisplayName}";
            TriggerCompletionGlance(descriptor, [row]);

            if (_settings.AutoOpenOutputFolder && _ctx is { Diagnostic: false })
                OpenFolderFor(row.PrimaryOutputPath);
        });
    }

    public void CancelCurrent()
    {
        lock (_ctsLock)
        {
            try { _activeCts?.Cancel(); }
            catch { }
        }
    }

    internal void TriggerCompletionGlance(OfficeToolDescriptor tool, IReadOnlyList<OfficeResultRow> okRows)
    {
        var allOutputs = okRows.SelectMany(r => r.AllOutputPaths).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToArray();
        if (allOutputs.Length == 0) return;

        long totalIn = okRows.Sum(r => r.InputBytes);
        long totalOut = okRows.Sum(r => r.OutputBytes);
        string meta;
        if (tool.Id is OfficeToolId.PdfCompress or OfficeToolId.ImageCompress && totalIn > 0)
        {
            var pct = (int)Math.Round((totalIn - totalOut) * 100.0 / totalIn);
            meta = pct >= 0
                ? Core.Loc.F("glance.office.reduced", okRows.Count, pct, OfficeOutputPaths.FormatBytes(totalOut))
                : Core.Loc.F("glance.office.files_size", okRows.Count, OfficeOutputPaths.FormatBytes(totalOut));
        }
        else
        {
            meta = allOutputs.Length == 1
                ? Core.Loc.F("glance.office.one_file_size", Path.GetFileName(allOutputs[0]), OfficeOutputPaths.FormatBytes(totalOut))
                : Core.Loc.F("glance.office.files_size", allOutputs.Length, OfficeOutputPaths.FormatBytes(totalOut));
        }

        _state.GlanceToolName = tool.Title;
        _state.GlanceTitle = Core.Loc.F("glance.office.done", tool.Title);
        _state.GlanceMeta = meta;
        _state.GlanceGlyph = tool.Glyph;
        _state.GlancePrimaryFile = allOutputs[0];
        _state.GlanceAllFiles = allOutputs;
        _state.GlancePriority = GlancePriority.OfficeToast;
        _state.HasGlance = true;

        StartGlanceTimer();
    }

    void StartGlanceTimer()
    {
        if (_ctx?.Settings.ReadOnly == true) return;
        _glanceRemainingMs = GlanceDurationMs;
        _glancePaused = _ctx?.Shell.IsIslandHovered == true;

        _glanceTimer ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
        _glanceTimer.Tick -= OnGlanceTimerTick;
        _glanceTimer.Tick += OnGlanceTimerTick;
        _glanceDeadlineMs = Environment.TickCount64 + _glanceRemainingMs;
        if (!_glancePaused)
            _glanceTimer.Start();
    }

    void OnGlanceTimerTick(object? sender, EventArgs e)
    {
        if (_glancePaused) return;
        if (Environment.TickCount64 >= _glanceDeadlineMs)
            DismissGlance();
    }

    void OnIslandHoverChanged(bool hovered)
    {
        if (!_state.HasGlance) return;
        if (hovered)
        {
            if (!_glancePaused)
            {
                _glancePaused = true;
                _glanceRemainingMs = Math.Max(400, _glanceDeadlineMs - Environment.TickCount64);
                _glanceTimer?.Stop();
            }
        }
        else if (_glancePaused)
        {
            _glancePaused = false;
            _glanceDeadlineMs = Environment.TickCount64 + _glanceRemainingMs;
            _glanceTimer?.Start();
        }
    }

    public void DismissGlance()
    {
        _glanceTimer?.Stop();
        _glancePaused = false;
        _state.HasGlance = false;
        _state.GlancePriority = GlancePriority.Default;
    }

    public void OpenGlanceFile()
    {
        var path = _state.GlancePrimaryFile;
        DismissGlance();
        OpenFile(path);
    }

    public void OpenGlanceFolder()
    {
        var path = _state.GlancePrimaryFile;
        DismissGlance();
        OpenFolderFor(path);
    }

    public void SendGlanceToTransfer()
    {
        var files = _state.GlanceAllFiles;
        DismissGlance();
        SendFilesToTransfer(files);
    }

    public void SendFilesToTransfer(string[] filePaths)
    {
        var valid = filePaths.Where(File.Exists).ToArray();
        if (valid.Length == 0) return;
        _ctx?.Bus.Post(new OfficeSendToTransferRequest(valid, OpenTransferTab: true));
    }

    public static void OpenFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        Task.Run(() =>
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
            catch (Exception ex) { Log.Warn($"Office: cannot open {path}", ex); }
        });
    }

    public static void OpenFolderFor(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        Task.Run(() =>
        {
            try
            {
                if (File.Exists(path))
                    Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{path}\"" })?.Dispose();
                else if (Directory.Exists(path))
                    Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = $"\"{path}\"" })?.Dispose();
            }
            catch (Exception ex) { Log.Warn($"Office: cannot reveal {path}", ex); }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _glanceTimer?.Stop();
        CancelCurrent();
        if (_ctx is not null)
            _ctx.Shell.IslandHoverChanged -= OnIslandHoverChanged;
    }
}
