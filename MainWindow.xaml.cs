using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Text.RegularExpressions;
using NAudio.MediaFoundation;
using NAudio.Wave;
using Forms = System.Windows.Forms;

namespace AudioSplitterApp;

public partial class MainWindow : Window
{
    private const string PromptForClipLengthMessage = "Audio loaded. Enter clip length to split.";

    private string? _selectedFilePath;
    private TimeSpan _audioDuration = TimeSpan.Zero;
    private bool _isBusy;
    private string _targetExtension = ".wav";
    private int? _targetBitRate;

    public ObservableCollection<SegmentInfo> Segments { get; } = new();

    private static readonly SolidColorBrush InfoBrush = CreateBrush(156, 163, 175);
    private static readonly SolidColorBrush SuccessBrush = CreateBrush(110, 231, 183);
    private static readonly SolidColorBrush ErrorBrush = CreateBrush(248, 113, 113);
    private static readonly Regex ClipLengthAllowedRegex = new("^[0-9:]*$", RegexOptions.Compiled);
    private static readonly int[] Mp3BitRates = new[] { 64000, 96000, 112000, 128000, 160000, 192000, 224000, 256000, 320000 };
    private static readonly int[] AacBitRates = new[] { 64000, 96000, 128000, 160000, 192000, 256000, 320000 };
    private static readonly int[] WmaBitRates = new[] { 64000, 96000, 128000, 160000, 192000, 256000 };

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;

        MediaFoundationApi.Startup();
        Closed += (_, _) => MediaFoundationApi.Shutdown();

    System.Windows.DataObject.AddPastingHandler(SegmentLengthTextBox, SegmentLengthTextBox_OnPaste);

        LoadCustomIconIfAvailable();

        AudioInfoTextBlock.Text = "—";
        ShowStatus("Pick an audio file to get started.");
        UpdateSplitButtonState();
    }

    private static SolidColorBrush CreateBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void LoadCustomIconIfAvailable()
    {
        const string iconFileName = "AppIcon.png";
        var searchPaths = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Assets", iconFileName),
            Path.Combine(AppContext.BaseDirectory, iconFileName),
            Path.Combine(Environment.CurrentDirectory, "Assets", iconFileName)
        };

        string? iconPath = null;
        foreach (var path in searchPaths)
        {
            if (File.Exists(path))
            {
                iconPath = path;
                break;
            }
        }

        if (iconPath == null)
        {
            return;
        }

        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(iconPath, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();

            LogoImage.Source = bitmap;
            LogoImage.Visibility = Visibility.Visible;
            LogoFallbackViewbox.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // Ignore icon load failures; fallback graphic stays visible.
        }
    }

    private void BrowseInputButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select audio file",
            Filter = "Audio Files|*.mp3;*.wav;*.wma;*.aac;*.m4a;*.flac;*.aif;*.aiff;*.ogg|All Files|*.*"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        _selectedFilePath = dialog.FileName;
        InputFileTextBox.Text = _selectedFilePath;
        Segments.Clear();

        _targetExtension = DetermineTargetExtension(_selectedFilePath);

        if (string.IsNullOrWhiteSpace(OutputFolderTextBox.Text))
        {
            OutputFolderTextBox.Text = SuggestOutputFolder(_selectedFilePath);
        }

        if (LoadAudioMetadata())
        {
            ShowStatus(PromptForClipLengthMessage, StatusLevel.Success);
        }
    }

    private void BrowseOutputButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        using var dialog = new Forms.FolderBrowserDialog();

        if (!string.IsNullOrWhiteSpace(OutputFolderTextBox.Text) && Directory.Exists(OutputFolderTextBox.Text))
        {
            dialog.SelectedPath = OutputFolderTextBox.Text;
        }

        if (dialog.ShowDialog() == Forms.DialogResult.OK)
        {
            OutputFolderTextBox.Text = dialog.SelectedPath;
        }

        UpdateSplitButtonState();
    }

    private void SegmentLengthTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(SegmentLengthTextBox.Text) &&
            StatusTextBlock.Text == PromptForClipLengthMessage)
        {
            ClearStatus();
        }

        UpdateSplitButtonState();
    }

    private void SegmentLengthTextBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox textBox)
        {
            return;
        }

        e.Handled = !IsClipLengthInputValid(textBox, e.Text);
    }

    private void SegmentLengthTextBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Space)
        {
            e.Handled = true;
        }
    }

    private void SegmentLengthTextBox_OnPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox textBox)
        {
            return;
        }

        if (!e.DataObject.GetDataPresent(System.Windows.DataFormats.Text))
        {
            e.CancelCommand();
            return;
        }

        var pasteText = e.DataObject.GetData(System.Windows.DataFormats.Text)?.ToString() ?? string.Empty;
        if (!IsClipLengthInputValid(textBox, pasteText))
        {
            e.CancelCommand();
        }
    }

    private static bool IsClipLengthInputValid(System.Windows.Controls.TextBox textBox, string newText)
    {
        var current = textBox.Text ?? string.Empty;
        var selectionStart = textBox.SelectionStart;
        var selectionLength = textBox.SelectionLength;

        selectionStart = Math.Clamp(selectionStart, 0, current.Length);
        selectionLength = Math.Clamp(selectionLength, 0, current.Length - selectionStart);

        var candidate = current.Remove(selectionStart, selectionLength).Insert(selectionStart, newText);
        return ClipLengthAllowedRegex.IsMatch(candidate);
    }

    private async void SplitButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_selectedFilePath) || !File.Exists(_selectedFilePath))
        {
            ShowStatus("Select a valid audio file before splitting.", StatusLevel.Error);
            return;
        }

        if (!TryParseSegmentLength(out var clipLength))
        {
            ShowStatus("Enter a valid clip length (e.g. 15, 05:00, 00:30:00).", StatusLevel.Error);
            return;
        }

        if (clipLength <= TimeSpan.Zero)
        {
            ShowStatus("Clip length must be greater than zero.", StatusLevel.Error);
            return;
        }

        if (_audioDuration <= clipLength)
        {
            ShowStatus("Audio is shorter than the requested clip length, nothing to split.", StatusLevel.Info);
            return;
        }

        var outputFolder = ResolveOutputFolder();

        _isBusy = true;
        UpdateSplitButtonState();
        Segments.Clear();
        SplitProgressBar.Visibility = Visibility.Visible;
        SplitProgressBar.IsIndeterminate = true;
        ShowStatus("Splitting audio…", StatusLevel.Info);

        try
        {
            var segments = await Task.Run(() => SplitAudioFile(_selectedFilePath!, outputFolder, clipLength));

            if (segments.Count == 0)
            {
                ShowStatus("Audio is shorter than the requested clip length, nothing to split.", StatusLevel.Info);
                return;
            }

            foreach (var segment in segments)
            {
                Segments.Add(segment);
            }

            ShowStatus($"Created {segments.Count} clip{(segments.Count == 1 ? string.Empty : "s")} in '{outputFolder}'.", StatusLevel.Success);

            if (OpenAfterSplitCheckBox.IsChecked == true)
            {
                TryOpenFolder(outputFolder);
            }
        }
        catch (Exception ex)
        {
            ShowStatus($"Split failed: {ex.Message}", StatusLevel.Error);
        }
        finally
        {
            SplitProgressBar.IsIndeterminate = false;
            SplitProgressBar.Visibility = Visibility.Collapsed;
            _isBusy = false;
            UpdateSplitButtonState();
        }
    }

    private List<SegmentInfo> SplitAudioFile(string inputPath, string outputFolder, TimeSpan clipLength)
    {
        Directory.CreateDirectory(outputFolder);

        using var reader = new AudioFileReader(inputPath);
        var totalDuration = reader.TotalTime;

        if (clipLength >= totalDuration)
        {
            return new List<SegmentInfo>();
        }

        var waveFormat = reader.WaveFormat;
        var samplesPerSegment = (long)Math.Round(clipLength.TotalSeconds * waveFormat.SampleRate * waveFormat.Channels);

        if (samplesPerSegment <= 0)
        {
            throw new InvalidOperationException("Clip length is too short for this audio format.");
        }

        var buffer = new float[Math.Max(4096, waveFormat.SampleRate * waveFormat.Channels)];
        var segments = new List<SegmentInfo>();

        WaveFileWriter? writer = null;
        string? tempWavePath = null;
        long samplesWrittenForSegment = 0;
        var segmentIndex = 1;

        try
        {
            int samplesRead;
            while ((samplesRead = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                var offset = 0;

                while (offset < samplesRead)
                {
                    if (writer == null)
                    {
                        tempWavePath = Path.Combine(outputFolder, $"{segmentIndex}_segment.wav");

                        if (File.Exists(tempWavePath))
                        {
                            File.Delete(tempWavePath);
                        }

                        writer = new WaveFileWriter(tempWavePath, reader.WaveFormat);
                        samplesWrittenForSegment = 0;
                    }

                    var samplesRemainingInSegment = samplesPerSegment - samplesWrittenForSegment;
                    var samplesAvailable = samplesRead - offset;
                    var samplesToWrite = (int)Math.Min(samplesRemainingInSegment, samplesAvailable);

                    writer.WriteSamples(buffer, offset, samplesToWrite);
                    offset += samplesToWrite;
                    samplesWrittenForSegment += samplesToWrite;

                    if (samplesWrittenForSegment >= samplesPerSegment)
                    {
                        FinalizeSegment();
                    }
                }
            }

            FinalizeSegment();
        }
        finally
        {
            writer?.Dispose();
        }

        return segments;

        void FinalizeSegment()
        {
            if (writer == null || tempWavePath == null || samplesWrittenForSegment == 0)
            {
                return;
            }

            writer.Dispose();

            var durationSeconds = samplesWrittenForSegment / (double)(waveFormat.SampleRate * waveFormat.Channels);
            var duration = TimeSpan.FromSeconds(durationSeconds);
            var finalPath = FinalizeSegmentFile(tempWavePath, segmentIndex, waveFormat);
            var fileName = Path.GetFileName(finalPath);

            segments.Add(new SegmentInfo(segmentIndex, fileName, duration, finalPath));

            writer = null;
            tempWavePath = null;
            samplesWrittenForSegment = 0;
            segmentIndex++;
        }
    }

    private string FinalizeSegmentFile(string tempWavePath, int segmentIndex, WaveFormat waveFormat)
    {
        var directory = Path.GetDirectoryName(tempWavePath) ?? Environment.CurrentDirectory;
        var extension = _targetExtension;
        var finalPath = Path.Combine(directory, $"{segmentIndex}{extension}");

        if (extension.Equals(".wav", StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(finalPath))
            {
                File.Delete(finalPath);
            }

            File.Move(tempWavePath, finalPath);
            return finalPath;
        }

        try
        {
            using var waveReader = new WaveFileReader(tempWavePath);

            if (File.Exists(finalPath))
            {
                File.Delete(finalPath);
            }

            var bitRate = ResolveBitRate(waveFormat.SampleRate, waveFormat.Channels);

            switch (extension)
            {
                case ".mp3":
                    MediaFoundationEncoder.EncodeToMp3(waveReader, finalPath, bitRate);
                    break;
                case ".m4a":
                    MediaFoundationEncoder.EncodeToAac(waveReader, finalPath, bitRate);
                    break;
                case ".wma":
                    MediaFoundationEncoder.EncodeToWma(waveReader, finalPath, bitRate);
                    break;
                default:
                    throw new NotSupportedException($"Encoding to '{extension}' is not supported.");
            }
        }
        finally
        {
            if (File.Exists(tempWavePath))
            {
                File.Delete(tempWavePath);
            }
        }

        return finalPath;
    }

    private bool LoadAudioMetadata()
    {
        if (string.IsNullOrWhiteSpace(_selectedFilePath) || !File.Exists(_selectedFilePath))
        {
            _audioDuration = TimeSpan.Zero;
            AudioInfoTextBlock.Text = "—";
            UpdateSplitButtonState();
            return false;
        }

        try
        {
            using var reader = new AudioFileReader(_selectedFilePath);
            _audioDuration = reader.TotalTime;

            var fileInfo = new FileInfo(_selectedFilePath);
            AudioInfoTextBlock.Text = $"{FormatDuration(_audioDuration)} · {FormatFileSize(fileInfo.Length)}";
            _targetBitRate = DetermineTargetBitRate(fileInfo.Length, _audioDuration, _targetExtension);
            UpdateSplitButtonState();
            return true;
        }
        catch (Exception ex)
        {
            _audioDuration = TimeSpan.Zero;
            AudioInfoTextBlock.Text = "—";
            ShowStatus($"Failed to read audio: {ex.Message}", StatusLevel.Error);
            UpdateSplitButtonState();
            return false;
        }
    }

    private void UpdateSplitButtonState()
    {
        if (SplitButton == null)
        {
            return;
        }

        var hasFile = !string.IsNullOrWhiteSpace(_selectedFilePath) && File.Exists(_selectedFilePath);
        var hasValidLength = TryParseSegmentLength(out _);
        SplitButton.IsEnabled = !_isBusy && hasFile && hasValidLength;
    }

    private bool TryParseSegmentLength(out TimeSpan clipLength)
    {
        clipLength = TimeSpan.Zero;

        var raw = SegmentLengthTextBox.Text?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        if (raw.Contains(':'))
        {
            if (TimeSpan.TryParse(raw, CultureInfo.CurrentCulture, out clipLength))
            {
                return clipLength > TimeSpan.Zero;
            }

            if (TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out clipLength))
            {
                return clipLength > TimeSpan.Zero;
            }

            return false;
        }

        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.CurrentCulture, out var minutes) ||
            double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out minutes))
        {
            clipLength = TimeSpan.FromMinutes(minutes);
            return clipLength > TimeSpan.Zero;
        }

        return false;
    }

    private string ResolveOutputFolder()
    {
        if (!string.IsNullOrWhiteSpace(OutputFolderTextBox.Text))
        {
            return OutputFolderTextBox.Text;
        }

        if (string.IsNullOrWhiteSpace(_selectedFilePath))
        {
            var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PulseSplit");
            OutputFolderTextBox.Text = fallback;
            return fallback;
        }

        var suggested = SuggestOutputFolder(_selectedFilePath);
        OutputFolderTextBox.Text = suggested;
        return suggested;
    }

    private static string SuggestOutputFolder(string inputFilePath)
    {
        var directory = Path.GetDirectoryName(inputFilePath) ?? Environment.CurrentDirectory;
        var name = Path.GetFileNameWithoutExtension(inputFilePath);
        return Path.Combine(directory, $"{name}_clips");
    }

    private void ShowStatus(string message, StatusLevel level = StatusLevel.Info)
    {
        StatusTextBlock.Text = message;

        StatusTextBlock.Foreground = level switch
        {
            StatusLevel.Success => SuccessBrush,
            StatusLevel.Error => ErrorBrush,
            _ => InfoBrush
        };
    }

    private void ClearStatus()
    {
        StatusTextBlock.Text = string.Empty;
    }

    private static string DetermineTargetExtension(string inputPath)
    {
        var ext = (Path.GetExtension(inputPath) ?? string.Empty).ToLowerInvariant();
        return ext switch
        {
            ".mp3" => ".mp3",
            ".m4a" or ".aac" => ".m4a",
            ".wma" => ".wma",
            ".wav" => ".wav",
            _ => ".wav"
        };
    }

    private static int? DetermineTargetBitRate(long fileSizeBytes, TimeSpan duration, string extension)
    {
        if (duration <= TimeSpan.Zero)
        {
            return null;
        }

        var bitsPerSecond = (int)Math.Round((fileSizeBytes * 8) / duration.TotalSeconds);
        if (bitsPerSecond <= 0)
        {
            return null;
        }

        return extension switch
        {
            ".mp3" => SnapToNearestBitRate(bitsPerSecond, Mp3BitRates),
            ".m4a" => SnapToNearestBitRate(bitsPerSecond, AacBitRates),
            ".wma" => SnapToNearestBitRate(bitsPerSecond, WmaBitRates),
            _ => null
        };
    }

    private static int SnapToNearestBitRate(int value, int[] allowedValues)
    {
        var best = allowedValues[0];
        var bestDistance = Math.Abs(value - best);

        foreach (var candidate in allowedValues)
        {
            var distance = Math.Abs(value - candidate);
            if (distance < bestDistance)
            {
                best = candidate;
                bestDistance = distance;
            }
        }

        return best;
    }

    private int ResolveBitRate(int sampleRate, int channels)
    {
        if (_targetBitRate.HasValue)
        {
            return _targetBitRate.Value;
        }

        return GetDefaultBitRate(sampleRate, channels);
    }

    private static int GetDefaultBitRate(int sampleRate, int channels)
    {
        if (sampleRate >= 48000)
        {
            return channels > 1 ? 192000 : 160000;
        }

        if (sampleRate >= 44100)
        {
            return channels > 1 ? 192000 : 160000;
        }

        return channels > 1 ? 128000 : 96000;
    }

    private static string FormatDuration(TimeSpan duration)
    {
        return duration.TotalHours >= 1
            ? duration.ToString(@"hh\:mm\:ss")
            : duration.ToString(@"mm\:ss");
    }

    private static string FormatFileSize(long bytes)
    {
        string[] suffixes = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var index = 0;

        while (value >= 1024 && index < suffixes.Length - 1)
        {
            value /= 1024;
            index++;
        }

        return $"{value:0.##} {suffixes[index]}";
    }

    private void SegmentsListView_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (SegmentsListView.SelectedItem is not SegmentInfo segment)
        {
            return;
        }

        if (!File.Exists(segment.FullPath))
        {
            ShowStatus("File no longer exists on disk.", StatusLevel.Error);
            return;
        }

        TryOpenFile(segment.FullPath);
    }

    private static void TryOpenFolder(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch
        {
            // Intentionally ignore, status text already covers success.
        }
    }

    private static void TryOpenFile(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch
        {
            // Fallback: ignore to avoid crashing the app.
        }
    }

    private enum StatusLevel
    {
        Info,
        Success,
        Error
    }
}

public sealed record SegmentInfo(int Index, string FileName, TimeSpan Duration, string FullPath)
{
    public string DurationText => Duration.TotalHours >= 1
        ? Duration.ToString(@"hh\:mm\:ss")
        : Duration.ToString(@"mm\:ss");
}