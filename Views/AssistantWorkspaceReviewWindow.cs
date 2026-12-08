using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using ClassIsland.AISmartClass.Services.Assistant;

namespace ClassIsland.AISmartClass.Views;

internal sealed record WorkspaceReviewDecision(bool Accepted, Guid[] Selected);

internal sealed class AssistantWorkspaceReviewWindow : Window
{
    internal AssistantWorkspaceReviewWindow(WorkspaceBatchReview review)
    {
        Title = "审核文件改动 · AIIsland";
        Width = 980;
        Height = 600;
        MinWidth = 680;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Styles.Add(new StyleInclude(new Uri("avares://ClassIsland.AISmartClass/"))
        { Source = new Uri("avares://ClassIsland.AISmartClass/Styles/AssistantUiStyles.axaml") });
        var layout = new Grid { ColumnDefinitions = new("250,*"), RowDefinitions = new("Auto,*,Auto"),
            Margin = new Thickness(20), ColumnSpacing = 16, RowSpacing = 12 };
        var instruction = new TextBlock { Text = "选择文件查看修改前后内容，勾选要保存的项目。" };
        Grid.SetColumnSpan(instruction, 2);
        layout.Children.Add(instruction);

        var files = new ListBox();
        Grid.SetRow(files, 1);
        layout.Children.Add(files);
        var preview = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch };
        Grid.SetRow(preview, 1);
        Grid.SetColumn(preview, 1);
        layout.Children.Add(preview);

        var save = new Button { Content = "保存所选文件", IsEnabled = false };
        save.Classes.Add("primary");
        var checks = review.Drafts.Select(draft => new CheckBox
        { Tag = draft, Content = new TextBlock { Text = review.DisplayPath(draft), TextWrapping = Avalonia.Media.TextWrapping.Wrap } }).ToArray();

        void Show(WorkspaceDraft draft) => preview.Content = AssistantWorkspaceWindow.Comparison(draft);
        void UpdateCount()
        {
            var count = checks.Count(check => check.IsChecked == true);
            save.IsEnabled = count > 0;
            save.Content = count > 0 ? $"保存所选文件（{count}）" : "保存所选文件";
        }

        var rows = checks.Select(check => new ListBoxItem { Content = check, Tag = check.Tag }).ToArray();
        files.ItemsSource = rows;
        files.SelectionChanged += (_, _) =>
        {
            if (files.SelectedItem is ListBoxItem { Tag: WorkspaceDraft draft }) Show(draft);
        };
        for (var index = 0; index < checks.Length; index++)
        {
            var row = rows[index];
            checks[index].IsCheckedChanged += (_, _) => { files.SelectedItem = row; UpdateCount(); };
        }
        files.SelectedIndex = 0;

        var reject = new Button { Content = "拒绝全部" };
        reject.Click += (_, _) => Close(new WorkspaceReviewDecision(false, []));
        var cancel = new Button { Content = "取消", IsCancel = true };
        cancel.Click += (_, _) => Close();
        save.Click += (_, _) => Close(new WorkspaceReviewDecision(true,
            checks.Where(check => check.IsChecked == true).Select(check => ((WorkspaceDraft)check.Tag!).Id).ToArray()));
        var footer = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        footer.Children.Add(cancel);
        footer.Children.Add(reject);
        footer.Children.Add(save);
        Grid.SetRow(footer, 2);
        Grid.SetColumnSpan(footer, 2);
        layout.Children.Add(footer);
        Content = layout;
    }
}
