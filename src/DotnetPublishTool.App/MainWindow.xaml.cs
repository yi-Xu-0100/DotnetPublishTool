using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using DotnetPublishTool.App.ViewModels;
using DotnetPublishTool.Core.Models;

namespace DotnetPublishTool.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.OnWindowLoaded();
    }

    private void RemoveRecentProject_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel || sender is not Button button)
        {
            return;
        }

        switch (button.DataContext)
        {
            case RecentProject project:
                viewModel.RemoveRecent(project);
                break;
            case RecentFrontendProject frontendProject:
                viewModel.RemoveFrontendRecent(frontendProject);
                break;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.LogText))
        {
            LogTextBox.ScrollToEnd();
        }
    }
}
