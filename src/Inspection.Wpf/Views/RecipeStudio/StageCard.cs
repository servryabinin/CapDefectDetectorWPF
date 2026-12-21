using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Inspection.Wpf.RecipeStudio;

public sealed class StageCard : HeaderedContentControl
{
    public static readonly DependencyProperty PictureProperty = DependencyProperty.Register(
        nameof(Picture), typeof(ImageSource), typeof(StageCard));
    public static readonly DependencyProperty CaptionProperty = DependencyProperty.Register(
        nameof(Caption), typeof(string), typeof(StageCard), new PropertyMetadata(""));
    public ImageSource? Picture { get => (ImageSource?)GetValue(PictureProperty); set => SetValue(PictureProperty, value); }
    public string Caption { get => (string)GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }
}
