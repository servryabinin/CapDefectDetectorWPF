using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Inspection.Wpf.Studio;

public sealed class StageCard : HeaderedContentControl
{
    public static readonly DependencyProperty PictureProperty = DependencyProperty.Register(
        nameof(Picture), typeof(ImageSource), typeof(StageCard));
    public static readonly DependencyProperty CaptionBrushProperty = DependencyProperty.Register(
        nameof(CaptionBrush), typeof(Brush), typeof(StageCard));
    public Brush? CaptionBrush { get => (Brush?)GetValue(CaptionBrushProperty); set => SetValue(CaptionBrushProperty, value); }
    public static readonly DependencyProperty CaptionProperty = DependencyProperty.Register(
        nameof(Caption), typeof(string), typeof(StageCard), new PropertyMetadata(""));
    public ImageSource? Picture { get => (ImageSource?)GetValue(PictureProperty); set => SetValue(PictureProperty, value); }
    public string Caption { get => (string)GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }
}
