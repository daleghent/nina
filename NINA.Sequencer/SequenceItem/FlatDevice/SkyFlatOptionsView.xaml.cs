using System.Windows;
using System.Windows.Controls;

namespace NINA.Sequencer.SequenceItem.FlatDevice {
    public partial class SkyFlatOptionsView : UserControl {
        public static readonly DependencyProperty ShowPointingChoiceProperty = DependencyProperty.Register(
            nameof(ShowPointingChoice), typeof(bool), typeof(SkyFlatOptionsView), new PropertyMetadata(true));

        public bool ShowPointingChoice {
            get => (bool)GetValue(ShowPointingChoiceProperty);
            set => SetValue(ShowPointingChoiceProperty, value);
        }

        public SkyFlatOptionsView() {
            InitializeComponent();
        }
    }
}
