using Teleport.CoreBridge.Models;

namespace Teleport.App.ViewModels;

public sealed class HistoryItemViewModel
{
    public TransferHistoryRecord Record { get; }
    public string FileName => Path.GetFileName(Record.RelPath);
    public string DirectionGlyph => Record.Direction == "push" ? "↑" : "↓";
    public string SizeLabel => FileItemViewModel.FormatBytes(Record.TotalBytes);
    public string StateLabel => Record.State;
    public string? LocalPath => Record.LocalPath;
    public bool HasLocalFile =>
        !string.IsNullOrWhiteSpace(Record.LocalPath) &&
        File.Exists(Record.LocalPath);

    public HistoryItemViewModel(TransferHistoryRecord record)
    {
        Record = record;
    }
}
