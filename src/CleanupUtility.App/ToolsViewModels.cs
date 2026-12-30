using CleanupUtility.Core;

namespace CleanupUtility.App;

/// <summary>A folder offered for copying to the new PC, with its size worked out in the background.</summary>
public sealed class TransferFolderVm : Notify
{
    private bool _include = true;
    private string _sizeText = "Measuring…";

    public TransferFolderVm(SourceFolder source) { Source = source; }

    public SourceFolder Source { get; }
    public string Name => Source.Name;
    public string Path => Source.Path;
    public long Bytes { get; private set; } = -1;
    public bool Custom => Source.Key == "Custom";
    public System.Windows.Visibility RemoveVisibility => Custom ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    public bool Include
    {
        get => _include;
        set { if (_include == value) return; _include = value; Raise(); Changed?.Invoke(); }
    }

    public string SizeText
    {
        get => _sizeText;
        private set { _sizeText = value; Raise(); }
    }

    public event Action? Changed;

    public void SetMeasure(FolderMeasure m)
    {
        Bytes = m.Bytes;
        SizeText = $"{Fmt.Size(m.Bytes)}, {m.Files:N0} files" + (m.CloudOnly > 0 ? $" ({m.CloudOnly:N0} online-only skipped)" : "");
        Changed?.Invoke();
    }
}

/// <summary>A destination drive for the transfer copy.</summary>
public sealed record TransferDestVm(string Root, string Text)
{
    public override string ToString() => Text;
}

/// <summary>Where one carried folder will land on this PC.</summary>
public sealed record ImportMapVm(string Name, string Detail, string Target);

/// <summary>A drive in the Format / ISO lists. Ones that may not be erased are shown, greyed out, with the reason.</summary>
public sealed class EraseVm
{
    public EraseVm(EraseCandidate c) { Drive = c; }
    public EraseCandidate Drive { get; }
    public bool Allowed => Drive.Allowed;
    public string Text => Drive.Allowed ? Drive.Describe() : $"{Drive.Describe()}  (not allowed: {Drive.WhyNot})";
    public override string ToString() => Text;
}
