using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Media;
using oaiResponsesAvalonia.Services;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Views
{
    public partial class GitInfoWindow : Window
    {
        private static readonly IBrush AddedLineBrush = new SolidColorBrush(Color.Parse("#008F00"));
        private static readonly IBrush RemovedLineBrush = new SolidColorBrush(Color.Parse("#D00000"));
        private static readonly IBrush HunkHeaderBrush = new SolidColorBrush(Color.Parse("#2875A7"));
        private static readonly IBrush DiffHeaderBrush = new SolidColorBrush(Color.Parse("#75628A"));
        private static readonly IBrush MetadataBrush = new SolidColorBrush(Color.Parse("#687386"));

        private readonly string? _workspaceRoot;
        private readonly GitStatusService _gitStatusService = new();

        public GitInfoWindow() : this(null)
        {
        }

        public GitInfoWindow(string? workspaceRoot)
        {
            InitializeComponent();
            _workspaceRoot = workspaceRoot;
            SetDiffText("Select a changed file to view its diff.");
            Opened += async (_, _) => await RefreshAsync();
        }

        private async void Refresh_Click(object? sender, RoutedEventArgs e) => await RefreshAsync();

        private async Task RefreshAsync()
        {
            RefreshButton.IsEnabled = false;
            ChangedFilesList.ItemsSource = Array.Empty<GitFileChange>();
            SetDiffText("Select a changed file to view its diff.");

            try
            {
                GitInfoTextBox.Text = await _gitStatusService.GetStatusAsync(_workspaceRoot);
                IReadOnlyList<GitFileChange> changes = await _gitStatusService.GetChangedFilesAsync(_workspaceRoot);
                ChangedFilesList.ItemsSource = changes;
                if (changes.Count == 0)
                    SetDiffText("No changed files were found, or Git status is unavailable.");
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

            SetDiffText("Loading diff…");
            string diff = await _gitStatusService.GetDiffAsync(_workspaceRoot, change);
            SetDiffText(diff);
        }

        private void SetDiffText(string text)
        {
            var inlines = DiffTextBlock.Inlines;
            if (inlines is null)
                return;

            inlines.Clear();
            string[] lines = text.Split('\n');

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].TrimEnd('\r');
                IBrush? foreground = GetDiffLineBrush(line);
                var run = new Run(line);

                if (foreground is not null)
                    run.Foreground = foreground;
                if (line.StartsWith("@@", StringComparison.Ordinal))
                    run.FontWeight = FontWeight.SemiBold;

                inlines.Add(run);
                if (i < lines.Length - 1)
                    inlines.Add(new LineBreak());
            }
        }

        private static IBrush? GetDiffLineBrush(string line)
        {
            if (line.StartsWith("+++ ", StringComparison.Ordinal)
                || line.StartsWith("--- ", StringComparison.Ordinal)
                || line == "+++"
                || line == "---")
                return MetadataBrush;
            if (line.StartsWith("+", StringComparison.Ordinal))
                return AddedLineBrush;
            if (line.StartsWith("-", StringComparison.Ordinal))
                return RemovedLineBrush;
            if (line.StartsWith("@@", StringComparison.Ordinal))
                return HunkHeaderBrush;
            if (line.StartsWith("diff --git ", StringComparison.Ordinal)
                || line.StartsWith("index ", StringComparison.Ordinal)
                || line.StartsWith("new file mode ", StringComparison.Ordinal)
                || line.StartsWith("deleted file mode ", StringComparison.Ordinal)
                || line.StartsWith("similarity index ", StringComparison.Ordinal)
                || line.StartsWith("rename from ", StringComparison.Ordinal)
                || line.StartsWith("rename to ", StringComparison.Ordinal))
                return DiffHeaderBrush;

            return null;
        }

        private void Close_Click(object? sender, RoutedEventArgs e) => Close();
    }
}
