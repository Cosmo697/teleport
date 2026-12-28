using CommunityToolkit.Mvvm.ComponentModel;
using Teleport.CoreBridge.Models;

namespace Teleport.App.ViewModels;

public sealed partial class TransferItemViewModel : ObservableObject
{
    public string TransferId { get; }
    public string PeerId { get; }
    public string Direction { get; }
    public string RelPath { get; }
    public string? LocalPath { get; set; }
    public string FileName => Path.GetFileName(RelPath);
    public string DirectionGlyph => Direction == "push" ? "↑" : "↓";

    [ObservableProperty] private ulong _bytesDone;
    [ObservableProperty] private ulong _totalBytes;
    [ObservableProperty] private ulong _speedBps;
    [ObservableProperty] private string _state = "active";
    [ObservableProperty] private string? _error;

    public bool IsFailedOrCancelled => State is "failed" or "cancelled";
    public bool CanRetry => IsFailedOrCancelled && !string.IsNullOrWhiteSpace(LocalPath);

    public TransferItemViewModel(TransferProgress progress)
    {
        TransferId = progress.TransferId;
        PeerId = progress.PeerId;
        Direction = progress.Direction;
        RelPath = progress.RelPath;
        LocalPath = progress.LocalPath;
        Update(progress);
    }

    public void Update(TransferProgress progress)
    {
        BytesDone = progress.BytesDone;
        TotalBytes = progress.TotalBytes;
        SpeedBps = progress.SpeedBps;
        State = progress.State;
        Error = progress.Error;
        if (!string.IsNullOrWhiteSpace(progress.LocalPath))
        {
            LocalPath = progress.LocalPath;
        }
        OnPropertyChanged(nameof(Percent));
        OnPropertyChanged(nameof(StatsLabel));
        OnPropertyChanged(nameof(IsFailedOrCancelled));
        OnPropertyChanged(nameof(CanRetry));
    }

    public double Percent => TotalBytes > 0 ? Math.Clamp((double)BytesDone * 100.0 / TotalBytes, 0, 100) : 0;

    public string StatsLabel => State switch
    {
        "failed" => "Failed",
        "cancelled" => "Cancelled",
        _ => SpeedBps > 0
            ? $"{Percent:0}%  {FileItemViewModel.FormatBytes(SpeedBps)}/s"
            : $"{Percent:0}%"
    };
}
