using System.Windows;
using System.Windows.Media;

namespace Haa.Wpf.Views.Controls;

public partial class ImagePreviewDialog : Window
{
    public ImagePreviewDialog(ImageSource image, string title)
    {
        InitializeComponent();
        Title = string.IsNullOrWhiteSpace(title) ? "步骤截图" : title;
        PreviewImage.Source = image;
    }
}
