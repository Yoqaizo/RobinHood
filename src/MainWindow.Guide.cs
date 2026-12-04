using System;
using System.Windows;
using System.Windows.Controls;
using RobinHood.Services;

namespace RobinHood;

public partial class MainWindow : Window
{
    private string _activeGuideCategory = "Home";

    #region Interactive App Guide Page (?)

    private void OpenGuide_Click(object sender, RoutedEventArgs e)
    {
        SwitchFullPage("Guide", recordHistory: true);
    }

    private void GuideCategory_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton rb || rb.Tag is not string cat)
            return;

        _activeGuideCategory = cat;
        if (GuideSearchBox != null && !string.IsNullOrEmpty(GuideSearchBox.Text))
        {
            _uiSyncDepth++;
            try { GuideSearchBox.Text = string.Empty; }
            finally { _uiSyncDepth = Math.Max(0, _uiSyncDepth - 1); }
        }

        RefreshGuideContent();
        if (GuideScrollViewer != null)
            GuideScrollViewer.ScrollToTop();
        AnimateFadeOnly(GuideItemsControl);
    }

    private void GuideSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsSyncingUi || !IsLoaded) return;
        RefreshGuideContent();
        if (GuideScrollViewer != null)
            GuideScrollViewer.ScrollToTop();
    }

    private void RefreshGuideContent()
    {
        if (GuideItemsControl == null) return;
        string query = GuideSearchBox?.Text?.Trim() ?? string.Empty;
        var items = GuideContentService.GetItems(_prefs.UiLanguage, _activeGuideCategory, query);
        GuideItemsControl.ItemsSource = items;
    }

    #endregion
}
