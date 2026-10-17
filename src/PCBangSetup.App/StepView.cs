using System.ComponentModel;
using PCBangSetup.Core;

namespace PCBangSetup.App;

public sealed class StepView(string id, string name, string description, int number) : INotifyPropertyChanged
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Message { get; private set; } = description;
    public string Status { get; private set; } = "대기";
    public string Color { get; private set; } = "#718197";
    public string Tint { get; private set; } = "#F0F3F7";
    public string Glyph { get; private set; } = number.ToString("00");
    public StepState State { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Set(StepState state, string message)
    {
        State = state; Message = message;
        (Status, Color, Tint, Glyph) = state switch
        {
            StepState.Running => ("진행 중", "#087F74", "#DFF4EF", "↻"),
            StepState.Completed => ("완료", "#087F74", "#DFF4EF", "✓"),
            StepState.UserConfirmed => ("직접 확인", "#087F74", "#DFF4EF", "✓"),
            StepState.WaitingForUser => ("입력 대기", "#A86B07", "#FFF1D7", "!"),
            StepState.Failed => ("실패", "#BA4141", "#FCE8E8", "!"),
            StepState.Skipped => ("건너뜀", "#718197", "#F0F3F7", "−"),
            StepState.Cancelled => ("중단", "#718197", "#F0F3F7", "■"),
            _ => ("대기", "#718197", "#F0F3F7", number.ToString("00"))
        };
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
}
