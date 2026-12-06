using System.ComponentModel;
using System.Runtime.CompilerServices;
using LiveCaptionsTranslator.Utils;

namespace LiveCaptionsTranslator.models
{
    public abstract class WindowStateBase : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        protected void Set<T>(ref T field, T value, [CallerMemberName] string propName = "")
        {
            field = value;
            OnPropertyChanged(propName);
        }

        public void OnPropertyChanged([CallerMemberName] string propName = "")
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
            Translator.Setting?.Save();
        }
    }

    public class MainWindowState : WindowStateBase
    {
        private bool topmost = true;
        private bool captionLogEnabled;
        private bool latencyShow;
        private int originalFontSize = 15;
        private int translatedFontSize = 18;

        public bool Topmost { get => topmost; set => Set(ref topmost, value); }
        public bool CaptionLogEnabled { get => captionLogEnabled; set => Set(ref captionLogEnabled, value); }
        public bool LatencyShow { get => latencyShow; set => Set(ref latencyShow, value); }
        public int OriginalFontSize { get => originalFontSize; set => Set(ref originalFontSize, value); }
        public int TranslatedFontSize { get => translatedFontSize; set => Set(ref translatedFontSize, value); }
    }

    public class OverlayWindowState : WindowStateBase
    {
        private int fontSize = 15;
        private Color fontColor = Color.White;
        private FontBold fontBold = FontBold.None;
        private double fontStroke;
        private Color backgroundColor = Color.Black;
        private int opacity = 150;

        public int FontSize { get => fontSize; set => Set(ref fontSize, value); }
        public Color FontColor { get => fontColor; set => Set(ref fontColor, value); }
        public FontBold FontBold { get => fontBold; set => Set(ref fontBold, value); }
        public double FontStroke { get => fontStroke; set => Set(ref fontStroke, value); }
        public Color BackgroundColor { get => backgroundColor; set => Set(ref backgroundColor, value); }
        public int Opacity { get => opacity; set => Set(ref opacity, value); }
    }
}
