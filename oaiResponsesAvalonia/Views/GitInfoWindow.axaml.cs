using Avalonia.Controls;
using Avalonia.Interactivity;
using oaiResponsesAvalonia.Services;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Views
{
    public partial class GitInfoWindow : Window
    {
        private readonly string? _workspaceRoot;
        private readonly GitStatusService _gitStatusService = new();

        public GitInfoWindow() : this(null)
        {
        }

        public GitInfoWindow(string? workspaceRoot)
        {
            InitializeComponent();
            _workspaceRoot = workspaceRoot;
            Opened += async (_, _) => await RefreshAsync();
        }

        private async void Refresh_Click(object? sender, RoutedEventArgs e) => await RefreshAsync();

        private async Task RefreshAsync()
        {
            RefreshButton.IsEnabled = false;
            ChangedFilesList.ItemsSource = Array.Empty<GitFileChange>();
            DiffTextBox.Text = "Select a changed file to view its diff.";

            try
            {
                GitInfoTextBox.Text = await _gitStatusService.GetStatusAsync(_workspaceRoot);
                IReadOnlyList<GitFileChange> changes = await _gitStatusService.GetChangedFilesAsync(_workspaceRoot);
                ChangedFilesList.ItemsSource = changes;
                if (changes.Count == 0)
                    DiffTextBox.Text = "No changed files were found, or Git status is unavailable.";
            }
            finally
            {
                RefreshButton.IsEnabled = true;
            }
        }

        private async void ChangedFilesList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (ChangedFilesList.SelectedItem is not GitFileChange change)
                return;

            DiffTextBox.Text = "Loading diff…";
            DiffTextBox.Text = await _gitStatusService.GetDiffAsync(_workspaceRoot, change);
        }

        private void Close_Click(object? sender, RoutedEventArgs e) => Close();
    }
}
