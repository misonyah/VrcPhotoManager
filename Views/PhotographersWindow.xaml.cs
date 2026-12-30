using System.Windows;
using VrcPhotoManager.Services.Gallery;

namespace VrcPhotoManager.Views;

/// <summary>Photos per photographer: library, VRCDN, gallery world.</summary>
public partial class PhotographersWindow : Window
{
    public PhotographersWindow(PhotographerStats stats)
    {
        InitializeComponent();
        DialogWindowBehavior.HideMinimizeAndMaximizeButtons(this);
        PhotographersList.ItemsSource = stats.Rows;
        SummaryText.Text = $"Total: {stats.Total.Library} in the library, {stats.Total.Uploaded} on VRCDN, {stats.Total.InGallery} in the gallery world";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
