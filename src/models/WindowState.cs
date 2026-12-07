using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using LiveCaptionsTranslator.Utils;

namespace LiveCaptionsTranslator.models;

public abstract class WindowStateBase : INotifyPropertyChanged
{
    [JsonIgnore]
    internal Setting? Owner { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T backingField, T value, [CallerMemberName] string propName = "")
    {
        backingField = value;
        OnPropertyChanged(propName);
    }

    public void OnPropertyChanged([CallerMemberName] string propName = "")
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
        Owner?.ScheduleSave();
    }
}

public class MainWindowState : WindowStateBase
{
    public bool Topmost { get; set => Set(ref field, value); } = true;
    public bool CaptionLogEnabled { get; set => Set(ref field, value); }
    public bool LatencyShow { get; set => Set(ref field, value); }
    public int OriginalFontSize { get; set => Set(ref field, value); } = 15;
    public int TranslatedFontSize { get; set => Set(ref field, value); } = 18;
}

public class OverlayWindowState : WindowStateBase
{
    public int FontSize { get; set => Set(ref field, value); } = 15;
    public Color FontColor { get; set => Set(ref field, value); } = Color.White;
    public FontBold FontBold { get; set => Set(ref field, value); } = FontBold.None;
    public double FontStroke { get; set => Set(ref field, value); }
    public Color BackgroundColor { get; set => Set(ref field, value); } = Color.Black;
    public int Opacity { get; set => Set(ref field, value); } = 150;
    public CaptionVisible OnlyMode { get; set => Set(ref field, value); } = CaptionVisible.Both;
    public CaptionLocation SwitchMode { get; set => Set(ref field, value); } = CaptionLocation.TranslationTop;
}
