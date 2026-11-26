using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;

namespace VideoCompressor;

public partial class MainWindow : Window
{
    private const string AppName = "Fast Free Video Converter";

    // Cada conversão do FFmpeg usa todos os núcleos por padrão; para converter vários vídeos
    // em paralelo é preciso dividir os núcleos entre os trabalhos simultâneos.
    private static readonly int Cores = Environment.ProcessorCount;
    private static readonly int ParallelJobs = Math.Clamp(Cores / 4, 2, 8);
    private static readonly int DefaultThreads = Math.Max(2, Cores / ParallelJobs);

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v", ".wmv", ".ts", ".mts", ".m2ts", ".3gp", ".flv", ".mpg", ".mpeg", ".ogv",
    };

    private static readonly string ThumbFolder = Path.Combine(Path.GetTempPath(), "FFVC_thumbs");

    private static readonly string? FfmpegPath = new[]
    {
        Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", "bin", "ffmpeg.exe"),
        Path.Combine(AppContext.BaseDirectory, "..", "tools", "ffmpeg", "bin", "ffmpeg.exe"),
        // builds com RID ficam em bin\<config>\<tfm>\<rid>
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tools", "ffmpeg", "bin", "ffmpeg.exe"),
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "tools", "ffmpeg", "bin", "ffmpeg.exe"),
    }.Select(Path.GetFullPath).FirstOrDefault(File.Exists);

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FastFreeVideoConverter", "settings.json");

    private readonly ObservableCollection<VideoJob> videos = [];
    private readonly HashSet<string> knownPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Process> activeProcesses = [];
    private readonly object processLock = new();
    private readonly SemaphoreSlim thumbGate = new(4);
    private UiSettings settings = new();
    private VideoJob[] snapshot = [];
    private Task? runTask;
    private string? gpuEncoder;
    private volatile bool cancelRequested;
    private bool busy;

    public MainWindow()
    {
        InitializeComponent();
        VideoList.ItemsSource = videos;
        TaskbarItemInfo = new TaskbarItemInfo();
        try { if (Directory.Exists(ThumbFolder)) Directory.Delete(ThumbFolder, true); } catch { }

        LoadSettings();
        SimultaneousLabel.Text = $"{ParallelJobs} vídeos simultâneos · {Cores} núcleos · {DefaultThreads} threads cada";
        UpdateQueueLabel();

        Loaded += async (_, _) => await DetectGpuAsync();
    }

    // ---------- infraestrutura ----------

    private void Post(Action action)
    {
        if (Dispatcher.CheckAccess()) action();
        else if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            Dispatcher.BeginInvoke(action, DispatcherPriority.Background);
    }

    private void SetBusy(bool on, bool allowCancel)
    {
        busy = on;
        ChooseButton.IsEnabled = !on;
        ClearButton.IsEnabled = !on;
        StartButton.IsEnabled = !on;
        FolderButton.IsEnabled = !on;
        OpenFolderButton.IsEnabled = !on;
        QualityBox.IsEnabled = !on;
        PresetBox.IsEnabled = !on;
        TargetSizeBox.IsEnabled = !on;
        OutputBox.IsEnabled = !on;
        KeepOriginalCheck.IsEnabled = !on;
        GpuCheck.IsEnabled = !on && gpuEncoder is not null;
        CancelButton.IsEnabled = on && allowCancel;
        foreach (var video in videos) video.CanConfigure = !on;
        if (!on && TaskbarItemInfo is not null) TaskbarItemInfo.ProgressState = TaskbarItemProgressState.None;
    }

    private static void ShowFfmpegMissing(Window owner)
    {
        MessageBox.Show(owner,
            "FFmpeg não encontrado.\n\nO aplicativo usa o FFmpeg que fica na pasta \"tools\", ao lado do executável:\n\n" +
            Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", "bin", "ffmpeg.exe") +
            "\n\nCopie a pasta \"tools\" junto do VideoCompressor.exe e abra novamente.",
            AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ---------- configurações salvas ----------

    private sealed class UiSettings
    {
        public string? OutputFolder { get; set; }
        public int QualityIndex { get; set; } = 1;
        public int PresetIndex { get; set; } = 1;
        public string TargetSize { get; set; } = "";
        public bool UseGpu { get; set; } = true;
        public bool KeepOriginalWhenBigger { get; set; } = true;
    }

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
                settings = JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(SettingsPath)) ?? new UiSettings();
        }
        catch { settings = new UiSettings(); }

        OutputBox.Text = settings.OutputFolder is { Length: > 0 } folder && Directory.Exists(folder)
            ? folder
            : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        QualityBox.SelectedIndex = Math.Clamp(settings.QualityIndex, 0, QualityBox.Items.Count - 1);
        PresetBox.SelectedIndex = Math.Clamp(settings.PresetIndex, 0, PresetBox.Items.Count - 1);
        TargetSizeBox.Text = settings.TargetSize;
        KeepOriginalCheck.IsChecked = settings.KeepOriginalWhenBigger;
        GpuCheck.IsChecked = settings.UseGpu;
    }

    private void SaveSettings()
    {
        try
        {
            settings.OutputFolder = OutputBox.Text.Trim();
            settings.QualityIndex = QualityBox.SelectedIndex;
            settings.PresetIndex = PresetBox.SelectedIndex;
            settings.TargetSize = TargetSizeBox.Text.Trim();
            settings.UseGpu = GpuCheck.IsChecked == true;
            settings.KeepOriginalWhenBigger = KeepOriginalCheck.IsChecked == true;
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    // ---------- aceleração por hardware ----------

    private async Task DetectGpuAsync()
    {
        var ffmpeg = FfmpegPath;
        if (ffmpeg is null)
        {
            GpuHint.Text = "FFmpeg não encontrado.";
            return;
        }

        var found = await Task.Run(async () =>
        {
            foreach (var encoder in new[] { "h264_nvenc", "h264_qsv", "h264_amf" })
                if (await CanEncodeAsync(ffmpeg, encoder)) return encoder;
            return null;
        });

        gpuEncoder = found;
        GpuCheck.IsEnabled = found is not null;
        GpuCheck.IsChecked = found is not null && settings.UseGpu;
        GpuHint.Text = found switch
        {
            "h264_nvenc" => "GPU NVIDIA detectada (NVENC) — usa a placa de vídeo para converter mais rápido.",
            "h264_qsv" => "GPU Intel detectada (Quick Sync) — usa a placa de vídeo para converter mais rápido.",
            "h264_amf" => "GPU AMD detectada (AMF) — usa a placa de vídeo para converter mais rápido.",
            _ => "Nenhuma GPU compatível encontrada — a conversão usa todos os núcleos do processador.",
        };
    }

    private static async Task<bool> CanEncodeAsync(string ffmpeg, string encoder)
    {
        try
        {
            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (var arg in new[]
                     {
                         "-hide_banner", "-loglevel", "error", "-f", "lavfi",
                         "-i", "color=c=black:s=320x240:r=25:d=0.4",
                         "-frames:v", "4", "-c:v", encoder, "-f", "null", "-",
                     })
                psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi);
            if (process is null) return false;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0;
        }
        catch { return false; }
    }

    // ---------- fila ----------

    private void UpdateQueueLabel()
    {
        InputLabel.Text = videos.Count switch
        {
            0 => "Nenhum vídeo selecionado",
            1 => "1 vídeo na fila",
            _ => $"{videos.Count} vídeos na fila",
        };
        QueueStatus.Text = videos.Count == 1 ? "1 vídeo" : $"{videos.Count} vídeos";
    }

    private void UpdateOverall()
    {
        var total = snapshot.Length;
        if (total == 0) return;
        var sum = 0d;
        var done = 0;
        var active = 0;
        foreach (var video in snapshot)
        {
            sum += video.Progress;
            if (video.Progress >= 100) done++;
            else if (video.Status.StartsWith("Convertendo", StringComparison.Ordinal) || video.Status.StartsWith("Preparando", StringComparison.Ordinal)) active++;
        }
        var percent = (int)Math.Round(sum / total);
        if (TaskbarItemInfo is not null)
        {
            TaskbarItemInfo.ProgressState = TaskbarItemProgressState.Normal;
            TaskbarItemInfo.ProgressValue = Math.Clamp(percent / 100d, 0, 1);
        }
        QueueStatus.Text = active > 0
            ? $"{done} de {total} prontos · {active} convertendo · {percent}%"
            : $"{done} de {total} prontos · {percent}%";
    }

    private void SetVideo(VideoJob video, string status, double progress)
    {
        Post(() =>
        {
            video.Status = status;
            video.Progress = progress;
            UpdateOverall();
        });
    }

    private async void Choose_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var dialog = new OpenFileDialog
        {
            Filter = "Vídeos|*.mp4;*.mkv;*.mov;*.avi;*.webm;*.m4v;*.wmv;*.ts;*.mts;*.m2ts;*.3gp|Todos os arquivos|*.*",
            Multiselect = true,
        };
        if (dialog.ShowDialog() != true) return;
        await AddFilesAsync(dialog.FileNames);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        var ok = !busy && e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (busy || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] dropped) return;

        var files = new List<string>();
        foreach (var item in dropped)
        {
            try
            {
                if (Directory.Exists(item))
                    files.AddRange(Directory.EnumerateFiles(item).Where(f => VideoExtensions.Contains(Path.GetExtension(f))));
                else if (File.Exists(item))
                    files.Add(item);
            }
            catch { }
        }
        if (files.Count > 0) await AddFilesAsync(files.ToArray());
    }

    private async Task AddFilesAsync(string[] incoming)
    {
        if (busy) return;
        var ffmpeg = FfmpegPath;
        if (ffmpeg is null) { ShowFfmpegMissing(this); return; }

        // Ignora arquivos já presentes na fila sem varrer a coleção a cada item.
        var paths = incoming.Where(File.Exists).Where(knownPaths.Add).ToArray();
        if (paths.Length == 0) return;

        SetBusy(true, allowCancel: false);
        var previousContent = ChooseButton.Content;
        var ignored = new List<string>();
        var probed = new int[1];
        try
        {
            var jobs = new VideoJob?[paths.Length];
            // Lê os metadados em paralelo para que centenas de vídeos não travem a janela.
            using var gate = new SemaphoreSlim(Math.Clamp(Cores, 2, 8));
            if (paths.Length > 1) ChooseButton.Content = $"Lendo vídeos… 0/{paths.Length}";
            await Task.WhenAll(paths.Select((path, index) => Task.Run(async () =>
            {
                await gate.WaitAsync();
                VideoInfo? info;
                try { info = await ProbeAsync(path, ffmpeg); }
                catch { info = null; }
                finally { gate.Release(); }

                if (info is { } found) jobs[index] = new VideoJob(path, found);
                else
                {
                    lock (knownPaths) knownPaths.Remove(path);
                    lock (ignored) ignored.Add(Path.GetFileName(path));
                }

                var current = Interlocked.Increment(ref probed[0]);
                if (paths.Length > 1)
                    Post(() => ChooseButton.Content = $"Lendo vídeos… {current}/{paths.Length}");
            })));

            foreach (var job in jobs)
            {
                if (job is null) continue;
                videos.Add(job);
                _ = LoadThumbnailAsync(job, ffmpeg);
            }

            if (ignored.Count > 0)
            {
                var sample = string.Join("\n", ignored.Take(8).Select(name => "• " + name));
                var more = ignored.Count > 8 ? $"\n… e mais {ignored.Count - 8}." : "";
                MessageBox.Show(this,
                    $"{ignored.Count} arquivo(s) ignorado(s): não foi possível ler a duração ou encontrar uma faixa de vídeo.\n\n{sample}{more}",
                    AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Erro ao ler os vídeos:\n\n{ex.Message}", AppName, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ChooseButton.Content = previousContent;
            SetBusy(false, allowCancel: false);
            UpdateQueueLabel();
        }
    }

    private async Task LoadThumbnailAsync(VideoJob video, string ffmpeg)
    {
        await thumbGate.WaitAsync();
        try
        {
            Directory.CreateDirectory(ThumbFolder);
            var key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(video.Path)))[..16];
            var target = Path.Combine(ThumbFolder, key + ".jpg");

            if (!File.Exists(target))
            {
                var seek = Math.Max(0, Math.Min(2, video.Duration / 3));
                var psi = new ProcessStartInfo(ffmpeg)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                };
                foreach (var arg in new[]
                         {
                             "-hide_banner", "-loglevel", "error", "-ss", seek.ToString("0.###", CultureInfo.InvariantCulture),
                             "-i", video.Path, "-frames:v", "1", "-vf", "scale=240:-2", "-q:v", "4", "-y", target,
                         })
                    psi.ArgumentList.Add(arg);

                using var process = Process.Start(psi);
                if (process is null) return;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try { await process.WaitForExitAsync(timeout.Token); }
                catch { try { process.Kill(true); } catch { } return; }
                if (process.ExitCode != 0 || !File.Exists(target)) return;
            }

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(target);
            bitmap.EndInit();
            bitmap.Freeze();

            var brush = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
            Post(() => video.Thumbnail = brush);
        }
        catch { }
        finally { thumbGate.Release(); }
    }

    private void RemoveItem_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (sender is FrameworkElement { DataContext: VideoJob job })
        {
            videos.Remove(job);
            knownPaths.Remove(job.Path);
            UpdateQueueLabel();
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        videos.Clear();
        knownPaths.Clear();
        UpdateQueueLabel();
    }

    private void Folder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Escolher pasta de destino" };
        if (dialog.ShowDialog() == true) OutputBox.Text = dialog.FolderName;
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = OutputBox.Text.Trim();
        if (folder.Length == 0) return;
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(Path.GetFullPath(folder)) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Não foi possível abrir a pasta:\n\n{ex.Message}", AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---------- conversão ----------

    private sealed record EncodeOptions(string Crf, string Preset, double? TargetMegabytes, string? GpuEncoder, bool KeepOriginalWhenBigger);

    private sealed class RunState
    {
        public int Cursor = -1;
        public int Succeeded;
        public int Kept;
        public int Failed;
        public int Cancelled;
        public long SourceBytes;
        public long OutputBytes;
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (videos.Count == 0)
        {
            MessageBox.Show(this, "Adicione pelo menos um vídeo.", AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var ffmpeg = FfmpegPath;
        if (ffmpeg is null) { ShowFfmpegMissing(this); return; }

        var folder = OutputBox.Text.Trim();
        if (folder.Length == 0)
        {
            MessageBox.Show(this, "Escolha a pasta de destino.", AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            folder = Path.GetFullPath(folder);
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Não foi possível usar a pasta de destino:\n\n{ex.Message}", AppName, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var options = new EncodeOptions(
            QualityBox.SelectedItem is ComboBoxItem { Tag: string crf } ? crf : "26",
            PresetBox.SelectedItem is ComboBoxItem { Tag: string preset } ? preset : "medium",
            ParseTargetSize(),
            GpuCheck.IsChecked == true ? gpuEncoder : null,
            KeepOriginalCheck.IsChecked == true);

        snapshot = videos.ToArray();
        foreach (var video in snapshot)
        {
            video.Status = "Na fila";
            video.Progress = 0;
            video.ErrorDetail = "";
        }

        if (!EnsureFreeSpace(folder, snapshot)) return;

        var total = snapshot.Length;
        var concurrency = Math.Min(ParallelJobs, total);
        // Com menos vídeos que o paralelismo máximo, cada um pode usar mais núcleos.
        var threads = Math.Max(1, Cores / concurrency);
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var state = new RunState();

        cancelRequested = false;
        SaveSettings();
        SetBusy(true, allowCancel: true);
        try
        {
            var workers = new Task[concurrency];
            for (var i = 0; i < concurrency; i++)
                workers[i] = Task.Run(() => WorkerAsync(ffmpeg, folder, options, threads, reserved, state));

            runTask = Task.WhenAll(workers);
            await runTask;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Erro durante a conversão:\n\n{ex.Message}", AppName, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            runTask = null;
            KillAll();
            if (cancelRequested)
            {
                foreach (var video in snapshot)
                {
                    if (video.Status != "Na fila") continue;
                    Interlocked.Increment(ref state.Cancelled);
                    SetVideo(video, "Cancelado", 0);
                }
            }
            SetBusy(false, allowCancel: false);
            ShowSummary(state);
        }
    }

    private double? ParseTargetSize()
    {
        var text = TargetSizeBox.Text.Trim().Replace(',', '.');
        if (text.Length == 0) return null;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var megabytes) && megabytes >= 1
            ? megabytes
            : null;
    }

    private bool EnsureFreeSpace(string folder, VideoJob[] jobs)
    {
        long sourceBytes = 0;
        foreach (var job in jobs) sourceBytes += job.OriginalBytes;
        var needed = Math.Max(300L * 1024 * 1024, (long)(sourceBytes * 0.35));
        try
        {
            var root = Path.GetPathRoot(folder);
            if (string.IsNullOrEmpty(root)) return true;
            var drive = new DriveInfo(root);
            if (!drive.IsReady || drive.AvailableFreeSpace >= needed) return true;

            MessageBox.Show(this,
                $"Espaço insuficiente em {drive.Name}\n\n" +
                $"Livre: {HumanSize(drive.AvailableFreeSpace)}\n" +
                $"Estimativa necessária: {HumanSize(needed)}\n\n" +
                "Libere espaço em disco ou escolha outra pasta e tente novamente.",
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        catch { return true; }
    }

    private async Task WorkerAsync(string ffmpeg, string folder, EncodeOptions options, int threads, HashSet<string> reserved, RunState state)
    {
        while (!cancelRequested)
        {
            var index = Interlocked.Increment(ref state.Cursor);
            if (index >= snapshot.Length) return;
            await ConvertAsync(snapshot[index], ffmpeg, folder, options, threads, reserved, state);
        }
    }

    private async Task ConvertAsync(VideoJob video, string ffmpeg, string folder, EncodeOptions options, int threads, HashSet<string> reserved, RunState state)
    {
        if (cancelRequested)
        {
            Interlocked.Increment(ref state.Cancelled);
            SetVideo(video, "Cancelado", 0);
            return;
        }

        // Nunca sobrescreve: se o nome já existe (ou foi reservado por outro trabalhador), usa um sufixo.
        string target;
        lock (reserved)
        {
            target = UniqueTarget(folder, Path.GetFileNameWithoutExtension(video.Path), reserved);
            reserved.Add(target);
        }

        SetVideo(video, "Preparando…", 0);
        try
        {
            if (!File.Exists(video.Path))
            {
                TryDelete(target);
                Interlocked.Increment(ref state.Failed);
                Post(() => video.ErrorDetail = "O arquivo original não existe mais.");
                SetVideo(video, "Arquivo não encontrado", 0);
                return;
            }

            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (var arg in BuildArguments(video, options, target, threads)) psi.ArgumentList.Add(arg);

            using var process = new Process { StartInfo = psi };
            if (!process.Start()) throw new InvalidOperationException("Não foi possível iniciar o FFmpeg.");
            lock (processLock) activeProcesses.Add(process);
            try
            {
                SetVideo(video, "Convertendo… 0%", 0);

                // Guarda as últimas linhas do FFmpeg para explicar falhas ao usuário.
                var errors = new Queue<string>();
                var stderrTask = Task.Run(async () =>
                {
                    try
                    {
                        while (await process.StandardError.ReadLineAsync() is { } line)
                        {
                            if (line.Length == 0) continue;
                            lock (errors) { errors.Enqueue(line); if (errors.Count > 12) errors.Dequeue(); }
                        }
                    }
                    catch { }
                });

                var lastPercent = -1;
                var speed = 0d;
                while (await process.StandardOutput.ReadLineAsync() is { } line)
                {
                    if (line.StartsWith("speed=", StringComparison.Ordinal))
                    {
                        speed = ParseSpeed(line) ?? speed;
                        continue;
                    }
                    if (ParseOutTime(line) is not long micros) continue;

                    var percent = Math.Clamp(micros / (video.Duration * 1_000_000d) * 100, 0, 99.9);
                    if ((int)percent == lastPercent) continue;
                    lastPercent = (int)percent;

                    var suffix = speed > 0
                        ? $" · {speed:0.0}× · faltam {EtaText(video.Duration * (1 - percent / 100d) / speed)}"
                        : "";
                    SetVideo(video, $"Convertendo… {percent:0}%{suffix}", percent);
                }

                await process.WaitForExitAsync();
                await stderrTask;
                var exitCode = process.ExitCode;

                if (cancelRequested)
                {
                    TryDelete(target);
                    Interlocked.Increment(ref state.Cancelled);
                    SetVideo(video, "Cancelado", 0);
                }
                else if (exitCode == 0)
                {
                    var size = new FileInfo(target).Length;
                    var source = video.OriginalBytes;
                    if (options.KeepOriginalWhenBigger && source > 0 && size >= source)
                    {
                        TryDelete(target);
                        Interlocked.Increment(ref state.Kept);
                        SetVideo(video, $"Original mantido · o novo arquivo ficaria maior ({HumanSize(size)} vs {HumanSize(source)})", 100);
                    }
                    else
                    {
                        Interlocked.Increment(ref state.Succeeded);
                        Interlocked.Add(ref state.SourceBytes, source);
                        Interlocked.Add(ref state.OutputBytes, size);
                        SetVideo(video, $"Concluído · {HumanSize(source)} → {HumanSize(size)}{DeltaText(source, size)}", 100);
                    }
                }
                else
                {
                    TryDelete(target);
                    Interlocked.Increment(ref state.Failed);
                    string detail;
                    lock (errors) detail = string.Join("\n", errors.Where(l => !l.StartsWith("frame=", StringComparison.Ordinal)));
                    var text = Trim(detail);
                    Post(() => video.ErrorDetail = text);
                    SetVideo(video, $"Falha na conversão (código {exitCode})", 0);
                }
            }
            finally
            {
                lock (processLock) activeProcesses.Remove(process);
            }
        }
        catch (Exception ex)
        {
            TryDelete(target);
            Interlocked.Increment(ref state.Failed);
            Post(() => video.ErrorDetail = ex.Message);
            SetVideo(video, $"Falha: {ex.Message}", 0);
        }
    }

    private void ShowSummary(RunState state)
    {
        var parts = new List<string> { $"{state.Succeeded} concluído(s)" };
        if (state.Kept > 0) parts.Add($"{state.Kept} mantido(s) no original");
        if (state.Failed > 0) parts.Add($"{state.Failed} falha(s)");
        if (state.Cancelled > 0) parts.Add($"{state.Cancelled} cancelado(s)");

        var summary = string.Join(" · ", parts);
        if (state.OutputBytes > 0 && state.SourceBytes > 0)
        {
            var percent = (state.OutputBytes - state.SourceBytes) * 100.0 / state.SourceBytes;
            summary += $" · {HumanSize(state.SourceBytes)} → {HumanSize(state.OutputBytes)}";
            if (percent <= -0.5) summary += $" (−{Math.Abs(percent):0}%)";
            else if (percent >= 0.5) summary += $" (+{percent:0}%)";
        }
        QueueStatus.Text = summary;

        if (!IsActive) FlashTaskbar();

        var failures = snapshot.Where(v => v.Status.StartsWith("Falha", StringComparison.Ordinal)).Take(4).ToArray();
        if (failures.Length == 0) return;

        var detail = string.Join("\n\n", failures.Select(v =>
            $"• {v.FileName}\n{(string.IsNullOrWhiteSpace(v.ErrorDetail) ? v.Status : v.ErrorDetail)}"));
        MessageBox.Show(this, $"{state.Failed} arquivo(s) não puderam ser convertidos:\n\n{detail}",
            AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static IEnumerable<string> BuildArguments(VideoJob video, EncodeOptions options, string target, int threads)
    {
        var args = new List<string> { "-y", "-nostdin", "-i", video.Path, "-map", "0:v:0" };
        if (video.HasAudio) args.AddRange(["-map", "0:a:0?"]);
        args.AddRange(["-map_metadata", "-1", "-map_chapters", "-1"]);

        var filters = new List<string>();
        var (width, height) = video.SelectedSize;
        if (width != video.Width || height != video.Height)
            filters.Add($"scale={width}:{height}:force_original_aspect_ratio=decrease:force_divisible_by=2");
        if (video.IsHdr)
            filters.Add($"zscale=matrixin={video.Matrix}:transferin={video.Transfer}:primariesin={video.Primaries}:transfer=linear:npl=100," +
                        "format=gbrpf32le,zscale=primaries=bt709,tonemap=tonemap=hable:desat=0," +
                        "zscale=transfer=bt709:matrix=bt709:primaries=bt709:range=tv,format=yuv420p");
        else
            filters.Add("format=yuv420p");
        args.Add("-vf");
        args.Add(string.Join(",", filters));

        var audioKbps = video.HasAudio ? AudioKbps(video.AudioChannels) : 0;
        var videoKbps = 0;
        if (options.TargetMegabytes is { } targetMb && video.Duration > 0)
        {
            var totalKbps = (long)(targetMb * 1024 * 1024 * 8 / video.Duration / 1000);
            videoKbps = (int)Math.Max(150, totalKbps - audioKbps - 4);
        }

        var crf = int.TryParse(options.Crf, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 26;
        var crfText = crf.ToString(CultureInfo.InvariantCulture);

        switch (options.GpuEncoder)
        {
            case "h264_nvenc":
                args.AddRange(["-c:v", "h264_nvenc", "-preset", options.Preset switch { "veryfast" => "p3", "slow" => "p7", _ => "p5" }]);
                if (videoKbps > 0)
                    args.AddRange(["-rc", "vbr", "-b:v", $"{videoKbps}k", "-maxrate", $"{videoKbps * 3 / 2}k", "-bufsize", $"{videoKbps * 2}k"]);
                else
                    args.AddRange(["-rc", "vbr", "-cq", crfText, "-b:v", "0"]);
                break;
            case "h264_qsv":
                args.AddRange(["-c:v", "h264_qsv", "-preset", options.Preset switch { "veryfast" => "fast", "slow" => "slow", _ => "medium" }]);
                if (videoKbps > 0)
                    args.AddRange(["-b:v", $"{videoKbps}k", "-maxrate", $"{videoKbps * 3 / 2}k"]);
                else
                    args.AddRange(["-global_quality", crfText]);
                break;
            case "h264_amf":
                args.AddRange(["-c:v", "h264_amf", "-quality", options.Preset == "veryfast" ? "speed" : "balanced"]);
                if (videoKbps > 0)
                    args.AddRange(["-rc", "vbr_peak", "-b:v", $"{videoKbps}k", "-maxrate", $"{videoKbps * 3 / 2}k"]);
                else
                    args.AddRange(["-rc", "cqp", "-qp_i", crfText, "-qp_p", crfText]);
                break;
            default:
                args.AddRange(["-c:v", "libx264", "-preset", options.Preset]);
                if (videoKbps > 0)
                    args.AddRange(["-b:v", $"{videoKbps}k", "-maxrate", $"{videoKbps * 3 / 2}k", "-bufsize", $"{videoKbps * 2}k"]);
                else
                    args.AddRange(["-crf", crfText]);
                args.AddRange(["-threads", threads.ToString(CultureInfo.InvariantCulture)]);
                break;
        }

        args.AddRange([
            "-pix_fmt", "yuv420p",
            "-colorspace", "bt709", "-color_trc", "bt709", "-color_primaries", "bt709",
        ]);

        if (video.HasAudio)
        {
            if (video.AudioCodec == "aac") args.AddRange(["-c:a", "copy"]);
            else args.AddRange(["-c:a", "aac", "-b:a", $"{audioKbps}k"]);
        }

        args.AddRange(["-movflags", "+faststart", "-progress", "pipe:1", "-nostats", target]);
        return args;
    }

    private static int AudioKbps(int channels) => channels switch
    {
        <= 1 => 96,
        2 => 160,
        <= 6 => 256,
        _ => 320,
    };

    private static long? ParseOutTime(string line)
    {
        const string prefix = "out_time_us=";
        if (line.StartsWith(prefix, StringComparison.Ordinal) &&
            long.TryParse(line.AsSpan(prefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var micros) &&
            micros >= 0)
            return micros;
        return null;
    }

    private static double? ParseSpeed(string line)
    {
        const string prefix = "speed=";
        if (!line.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var value = line.AsSpan(prefix.Length).Trim();
        if (value.Length > 0 && (value[^1] == 'x' || value[^1] == 'X')) value = value[..^1];
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var speed) && speed > 0 ? speed : null;
    }

    private static string EtaText(double seconds)
    {
        if (seconds <= 0) return "quase pronto";
        if (seconds < 60) return $"~{seconds:0} s";
        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1 ? $"~{(int)span.TotalHours} h {span.Minutes:00} min" : $"~{span.Minutes} min";
    }

    private static string DeltaText(long source, long output)
    {
        if (source <= 0) return "";
        var percent = (output - source) * 100.0 / source;
        if (percent <= -0.5) return $" (−{Math.Abs(percent):0}%)";
        if (percent >= 0.5) return $" (+{percent:0}%)";
        return "";
    }

    private static string Trim(string text) => text.Length <= 600 ? text : text[^600..];

    private static async Task<VideoInfo?> ProbeAsync(string file, string ffmpeg)
    {
        var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-hide_banner", "-nostdin", "-i", file }) psi.ArgumentList.Add(arg);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var process = Process.Start(psi);
        if (process is null) return null;
        try
        {
            var stderr = await process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return ParseProbe(stderr, file);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch { }
            return null;
        }
    }

    private static VideoInfo? ParseProbe(string text, string file)
    {
        var durationMatch = Regex.Match(text, @"Duration: (\d{2}:\d{2}:\d{2}(?:\.\d+)?)");
        if (!durationMatch.Success ||
            !TimeSpan.TryParse(durationMatch.Groups[1].Value, CultureInfo.InvariantCulture, out var duration) ||
            duration <= TimeSpan.Zero)
            return null;

        var streamMatch = Regex.Match(text, @"Stream #\d+:\d+[^\r\n]*Video:[^\r\n]*");
        if (!streamMatch.Success) return null;
        var line = streamMatch.Value;

        var sizeMatch = Regex.Match(line, @"(?<!\w)(\d{2,5})x(\d{2,5})");
        if (!sizeMatch.Success || !int.TryParse(sizeMatch.Groups[1].Value, out var width) || !int.TryParse(sizeMatch.Groups[2].Value, out var height)) return null;
        if (width < 16 || height < 16) return null;

        // Vídeos de celular trazem rotação nos metadados: a imagem exibida é a invertida.
        var rotationMatch = Regex.Match(text, @"rotation of (-?\d+(?:\.\d+)?)");
        if (rotationMatch.Success &&
            double.TryParse(rotationMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rotation) &&
            Math.Abs(Math.Abs(rotation % 180) - 90) < 1)
            (width, height) = (height, width);

        var matrix = "";
        var primaries = "";
        var transfer = "";
        var colorMatch = Regex.Match(line, @"\((?<range>[a-z]+),\s*(?<props>[^,()]+),");
        if (colorMatch.Success)
        {
            var parts = colorMatch.Groups["props"].Value.Split('/');
            if (parts.Length == 3) { matrix = parts[0].Trim(); primaries = parts[1].Trim(); transfer = parts[2].Trim(); }
        }
        static bool Known(string value) => value.Length > 0 && value != "unknown" && value != "reserved";
        var isHdr = Known(matrix) && Known(primaries) && Known(transfer) && transfer is "smpte2084" or "arib-std-b67";

        // Primeira faixa de áudio: usada para decidir entre copiar e reencodar.
        var audioCodec = "";
        var audioChannels = 0;
        var audioMatch = Regex.Match(text, @"Stream #\d+:\d+[^\r\n]*Audio:\s*([^\r\n]*)");
        if (audioMatch.Success)
        {
            var audioLine = audioMatch.Groups[1].Value;
            var codecMatch = Regex.Match(audioLine, @"^\s*([A-Za-z0-9_]+)");
            if (codecMatch.Success) audioCodec = codecMatch.Groups[1].Value.ToLowerInvariant();

            var channelsMatch = Regex.Match(audioLine, @"(\d+)\s+channels");
            if (channelsMatch.Success) int.TryParse(channelsMatch.Groups[1].Value, out audioChannels);
            if (audioChannels == 0)
            {
                if (audioLine.Contains("stereo", StringComparison.OrdinalIgnoreCase)) audioChannels = 2;
                else if (audioLine.Contains("mono", StringComparison.OrdinalIgnoreCase)) audioChannels = 1;
                else if (audioLine.Contains("5.1", StringComparison.OrdinalIgnoreCase)) audioChannels = 6;
                else if (audioLine.Contains("7.1", StringComparison.OrdinalIgnoreCase)) audioChannels = 8;
            }
        }

        long bytes = 0;
        try { bytes = new FileInfo(file).Length; } catch { }

        return new VideoInfo(duration.TotalSeconds, width, height, bytes, isHdr,
            isHdr ? matrix : "", isHdr ? primaries : "", isHdr ? transfer : "", audioCodec, audioChannels);
    }

    private static string UniqueTarget(string folder, string baseName, HashSet<string> reserved)
    {
        var candidate = Path.Combine(folder, baseName + "_compactado.mp4");
        for (var i = 2; File.Exists(candidate) || reserved.Contains(candidate); i++)
            candidate = Path.Combine(folder, $"{baseName}_compactado ({i}).mp4");
        return candidate;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string HumanSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024d:0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1048576d:0.0} MB";
        return $"{bytes / 1073741824d:0.00} GB";
    }

    // ---------- cancelar / fechar ----------

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        cancelRequested = true;
        KillAll();
    }

    private void KillAll()
    {
        lock (processLock)
        {
            foreach (var process in activeProcesses)
            {
                try { if (!process.HasExited) process.Kill(true); } catch { }
            }
            activeProcesses.Clear();
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        SaveSettings();
        if (!busy) return;
        var answer = MessageBox.Show(this, "Há uma conversão em andamento.\n\nCancelar e sair?", AppName,
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) { e.Cancel = true; return; }

        cancelRequested = true;
        KillAll();
        try { runTask?.Wait(TimeSpan.FromSeconds(3)); } catch { }
    }

    // ---------- aviso na barra de tarefas ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public IntPtr Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FlashInfo info);

    private void FlashTaskbar()
    {
        try
        {
            var info = new FlashInfo
            {
                Size = (uint)Marshal.SizeOf<FlashInfo>(),
                Window = new WindowInteropHelper(this).Handle,
                Flags = 0x00000002 | 0x00000004, // barra de tarefas, até a janela ficar ativa
                Count = 3,
                Timeout = 0,
            };
            FlashWindowEx(ref info);
        }
        catch { }
    }

    // ---------- modelos ----------

    public sealed class VideoJob : INotifyPropertyChanged
    {
        private double progress;
        private string status = "Na fila";
        private string errorDetail = "";
        private bool canConfigure = true;
        private ImageBrush? thumbnail;
        private ResolutionOption selectedOption;

        public string Path { get; }
        public string FileName => System.IO.Path.GetFileName(Path);
        public int Width { get; }
        public int Height { get; }
        public double Duration { get; }
        public bool IsHdr { get; }
        public string Matrix { get; }
        public string Primaries { get; }
        public string Transfer { get; }
        public string AudioCodec { get; }
        public int AudioChannels { get; }
        public bool HasAudio => AudioCodec.Length > 0;
        public long OriginalBytes { get; }
        public List<ResolutionOption> Options { get; }

        public string OriginalResolution
        {
            get
            {
                var detail = $"{Width} × {Height}";
                if (OriginalBytes > 0) detail += $" · {HumanSize(OriginalBytes)}";
                if (IsHdr) detail += " · HDR";
                return "Original: " + detail;
            }
        }

        public ResolutionOption SelectedOption
        {
            get => selectedOption;
            set
            {
                if (value is null) return;
                selectedOption = value;
                OnChanged();
            }
        }

        public (int Width, int Height) SelectedSize => (SelectedOption.Width, SelectedOption.Height);

        public ImageBrush? Thumbnail
        {
            get => thumbnail;
            set { if (ReferenceEquals(thumbnail, value)) return; thumbnail = value; OnChanged(); }
        }

        public bool CanConfigure
        {
            get => canConfigure;
            set { if (canConfigure == value) return; canConfigure = value; OnChanged(); }
        }

        public string ErrorDetail
        {
            get => errorDetail;
            set { if (errorDetail == value) return; errorDetail = value; OnChanged(); }
        }

        public double Progress
        {
            get => progress;
            set { if (Math.Abs(progress - value) < 0.01) return; progress = value; OnChanged(); }
        }

        public string Status
        {
            get => status;
            set { if (status == value) return; status = value; OnChanged(); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public VideoJob(string path, VideoInfo info)
        {
            Path = path;
            Width = info.Width;
            Height = info.Height;
            Duration = info.Duration;
            IsHdr = info.IsHdr;
            Matrix = info.Matrix;
            Primaries = info.Primaries;
            Transfer = info.Transfer;
            AudioCodec = info.AudioCodec;
            AudioChannels = info.AudioChannels;
            OriginalBytes = info.Bytes;

            var options = new List<ResolutionOption> { new($"Manter original · {Width} × {Height}", Width, Height) };
            foreach (var height in new[] { 2160, 1440, 1080, 720, 480, 360, 240 })
            {
                if (height >= Height) continue;
                var width = (int)Math.Round(Width * (height / (double)Height) / 2) * 2;
                if (width < 16 || width >= Width) continue;
                if (options.Any(option => option.Width == width && option.Height == height)) continue;
                options.Add(new($"{width} × {height}", width, height));
            }
            Options = options;
            selectedOption = options[0];
        }

        private void OnChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public readonly record struct VideoInfo(
    double Duration, int Width, int Height, long Bytes, bool IsHdr,
    string Matrix, string Primaries, string Transfer, string AudioCodec, int AudioChannels);

public sealed record ResolutionOption(string Label, int Width, int Height)
{
    public override string ToString() => Label;
}
