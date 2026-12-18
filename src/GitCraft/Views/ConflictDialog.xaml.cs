using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GitCraft.Models;
using GitCraft.Services;

namespace GitCraft.Views;

/// <summary>
/// Three-way conflict editor: the base/ours/theirs versions on top, and below them the merged
/// result as one editable block per conflict chunk (common lines sit between them read-only).
/// The dialog never touches the file itself; it returns the merged text (or a delete /
/// external-editor outcome) for the view model to write through the git service.
/// </summary>
public partial class ConflictDialog : Window
{
    private enum ChoiceState
    {
        Unresolved,
        Ours,
        Theirs,
        Both,
        Edited
    }

    private sealed class ChunkEditor
    {
        public required ConflictChunk Chunk { get; init; }
        public required int Number { get; init; }
        public required TextBox Editor { get; init; }
        public required TextBlock StateText { get; init; }
        public ChoiceState State { get; set; } = ChoiceState.Unresolved;
        public bool Applying { get; set; }

        public bool IsResolved => State != ChoiceState.Unresolved;
    }

    private readonly ConflictVersions _versions;
    private readonly ConflictDocument _document;
    private readonly List<ChunkEditor> _editors = new();
    private readonly Dictionary<int, ChunkEditor> _editorsByIndex = new();

    private TextBox? _wholeFileEditor;
    private bool _deleteFile;

    public ConflictDialog(ConflictVersions versions, string? progressText = null)
    {
        ArgumentNullException.ThrowIfNull(versions);

        InitializeComponent();
        DialogChrome.Apply(this);

        _versions = versions;
        _document = ConflictParser.Parse(versions.WorkingText);

        FileText.Text = versions.Path;
        FileText.ToolTip = versions.Path;
        ProgressText.Text = progressText ?? string.Empty;

        BaseHeader.Text = versions.HasBase ? "Base" : "Base — missing";
        OursHeader.Text = versions.HasOurs ? "Ours" : "Ours — missing";
        TheirsHeader.Text = versions.HasTheirs ? "Theirs" : "Theirs — missing";
        BasePane.Text = Display(versions.BaseDisplay);
        OursPane.Text = Display(versions.OursDisplay);
        TheirsPane.Text = Display(versions.TheirsDisplay);

        BuildBlocks();
        UpdateSummary();

        Loaded += (_, _) => FocusInitialEditor();
    }

    /// <summary>The outcome chosen by the user; null when the dialog was cancelled.</summary>
    public ConflictDialogResult? Result { get; private set; }

    // ────────────────────────────── Block construction ──────────────────────────────

    private void BuildBlocks()
    {
        if (_document.ConflictCount == 0)
        {
            // No inline markers (delete/modify, or both sides deleted): the whole working
            // file is the merged result and can be edited or replaced by either side.
            ResolveAllPanel.Visibility = Visibility.Collapsed;
            WholeFilePanel.Visibility = Visibility.Visible;

            var caption = new TextBlock
            {
                Text = "This conflict has no inline markers (one side deleted the file). Edit the result, "
                    + "choose a side above, or delete the file below.",
                Style = FindStyle("Text.Caption")
            };
            caption.SetResourceReference(ForegroundProperty, "Brush.TextSecondary");
            caption.TextWrapping = TextWrapping.Wrap;
            caption.Margin = new Thickness(0, 0, 0, 8);
            BlocksPanel.Children.Add(caption);

            _wholeFileEditor = CreateEditor(_versions.WorkingText, readOnly: false, minHeight: 180, maxHeight: 560);
            _wholeFileEditor.TextChanged += (_, _) => UpdateSummary();
            BlocksPanel.Children.Add(_wholeFileEditor);
            return;
        }

        ResolveAllPanel.Visibility = Visibility.Visible;
        WholeFilePanel.Visibility = Visibility.Collapsed;

        var number = 0;
        foreach (var chunk in _document.Chunks)
        {
            if (!chunk.IsConflict)
            {
                if (chunk.Text.Length == 0) continue;

                var commonEditor = CreateEditor(
                    chunk.Text.TrimEnd('\n'),
                    readOnly: true,
                    minHeight: 34,
                    maxHeight: 190);
                commonEditor.BorderThickness = new Thickness(0);
                commonEditor.Margin = new Thickness(0, 0, 0, 10);
                BlocksPanel.Children.Add(commonEditor);
                continue;
            }

            number++;
            BlocksPanel.Children.Add(BuildConflictBlock(chunk, number));
        }
    }

    private Border BuildConflictBlock(ConflictChunk chunk, int number)
    {
        var editor = CreateEditor(string.Empty, readOnly: false, minHeight: 58, maxHeight: 190);

        var stateText = new TextBlock
        {
            Style = FindStyle("Text.CaptionStrong"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };

        var chunkEditor = new ChunkEditor
        {
            Chunk = chunk,
            Number = number,
            Editor = editor,
            StateText = stateText
        };

        editor.TextChanged += (_, _) =>
        {
            if (chunkEditor.Applying) return;
            chunkEditor.State = ChoiceState.Edited;
            RefreshChunkState(chunkEditor);
            UpdateSummary();
        };

        var header = new Grid();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ChoiceButton(chunkEditor, "Ours", ConflictSideChoice.Ours));
        buttons.Children.Add(ChoiceButton(chunkEditor, "Theirs", ConflictSideChoice.Theirs));
        buttons.Children.Add(ChoiceButton(chunkEditor, "Both", ConflictSideChoice.Both));
        header.Children.Add(buttons);

        var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var titleText = new TextBlock
        {
            Text = $"Conflict {number}",
            Style = FindStyle("Text.BodyStrong"),
            VerticalAlignment = VerticalAlignment.Center
        };
        title.Children.Add(titleText);
        title.Children.Add(stateText);
        header.Children.Add(title);

        var labels = new TextBlock
        {
            Style = FindStyle("Text.Caption"),
            Text = DescribeLabels(chunk),
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        labels.SetResourceReference(ForegroundProperty, "Brush.TextMuted");

        editor.Margin = new Thickness(0, 8, 0, 0);
        AutomationProperties.SetName(editor, $"Conflict {number} result");

        var content = new StackPanel();
        content.Children.Add(header);
        content.Children.Add(labels);
        content.Children.Add(editor);

        var card = new Border
        {
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 0, 10),
            BorderThickness = new Thickness(1)
        };
        card.SetResourceReference(BackgroundProperty, "Brush.SurfaceRaised");
        card.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        if (TryFindResource("Radius.Medium") is CornerRadius radius)
        {
            card.CornerRadius = radius;
        }

        card.Child = content;

        _editors.Add(chunkEditor);
        _editorsByIndex[chunk.Index] = chunkEditor;
        RefreshChunkState(chunkEditor);
        return card;
    }

    private Button ChoiceButton(ChunkEditor editor, string content, ConflictSideChoice choice)
    {
        var button = new Button
        {
            Style = FindStyle("Button.Ghost"),
            Content = content,
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(6, 0, 0, 0)
        };
        AutomationProperties.SetName(button, $"Conflict {editor.Number}: use {content.ToLowerInvariant()}");
        button.ToolTip = choice switch
        {
            ConflictSideChoice.Ours => "Keep only our lines for this conflict",
            ConflictSideChoice.Theirs => "Keep only their lines for this conflict",
            _ => "Keep ours followed by theirs for this conflict"
        };
        button.Click += (_, _) => ApplyChoice(editor, choice);
        return button;
    }

    private static string DescribeLabels(ConflictChunk chunk)
    {
        var ours = string.IsNullOrEmpty(chunk.OursLabel) ? "ours" : $"ours · {chunk.OursLabel}";
        var theirs = string.IsNullOrEmpty(chunk.TheirsLabel) ? "theirs" : $"theirs · {chunk.TheirsLabel}";
        var text = $"{ours}  vs  {theirs}";
        if (chunk.HasBase)
        {
            text += string.IsNullOrEmpty(chunk.BaseLabel)
                ? "  ·  base recorded"
                : $"  ·  base · {chunk.BaseLabel}";
        }

        return text;
    }

    // ────────────────────────────── Choices & summary ──────────────────────────────

    private void ApplyChoice(ChunkEditor editor, ConflictSideChoice choice)
    {
        if (_deleteFile)
        {
            SetDeleteFile(false);
        }

        editor.Applying = true;
        try
        {
            editor.Editor.Text = Display(ConflictParser.ChooseText(editor.Chunk, choice));
        }
        finally
        {
            editor.Applying = false;
        }

        editor.State = choice switch
        {
            ConflictSideChoice.Ours => ChoiceState.Ours,
            ConflictSideChoice.Theirs => ChoiceState.Theirs,
            _ => ChoiceState.Both
        };
        RefreshChunkState(editor);
        UpdateSummary();
    }

    private void RefreshChunkState(ChunkEditor editor)
    {
        editor.StateText.Text = editor.State switch
        {
            ChoiceState.Unresolved => "Not resolved",
            ChoiceState.Ours => "Using ours",
            ChoiceState.Theirs => "Using theirs",
            ChoiceState.Both => "Using both",
            _ => "Edited"
        };
        editor.StateText.SetResourceReference(
            ForegroundProperty,
            editor.State == ChoiceState.Unresolved ? "Brush.Warning" : "Brush.Success");
    }

    private void UpdateSummary()
    {
        if (_deleteFile)
        {
            SummaryText.Text = "File will be deleted.";
            return;
        }

        if (_editors.Count > 0)
        {
            var resolved = _editors.Count(editor => editor.IsResolved);
            SummaryText.Text = resolved == _editors.Count
                ? $"All {_editors.Count} conflicts resolved."
                : $"{resolved} of {_editors.Count} conflicts resolved.";
            return;
        }

        SummaryText.Text = _versions.WorkingText.Length == 0
            ? "The file is empty — choose a side or type the result."
            : "Edit the result, then save.";
    }

    private void SetDeleteFile(bool value)
    {
        _deleteFile = value;
        DeleteNotice.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        BlocksScroll.IsEnabled = !value;
        DeleteFileButton.Content = value ? "Keep file instead" : "Delete file";
        UpdateSummary();
    }

    // ────────────────────────────── Actions ──────────────────────────────

    private void ResolveAllOurs_Click(object sender, RoutedEventArgs e) => ApplyToAll(ConflictSideChoice.Ours);

    private void ResolveAllTheirs_Click(object sender, RoutedEventArgs e) => ApplyToAll(ConflictSideChoice.Theirs);

    private void ResolveAllBoth_Click(object sender, RoutedEventArgs e) => ApplyToAll(ConflictSideChoice.Both);

    private void ApplyToAll(ConflictSideChoice choice)
    {
        foreach (var editor in _editors)
        {
            ApplyChoice(editor, choice);
        }
    }

    private void UseOursWholeFile_Click(object sender, RoutedEventArgs e) => UseWholeFile(_versions.OursText);

    private void UseTheirsWholeFile_Click(object sender, RoutedEventArgs e) => UseWholeFile(_versions.TheirsText);

    private void UseWholeFile(string? text)
    {
        if (_wholeFileEditor is null) return;

        if (text is null)
        {
            // Choosing the side that deleted the file is the delete outcome.
            SetDeleteFile(true);
            return;
        }

        SetDeleteFile(false);
        _wholeFileEditor.Text = Display(text);
        _wholeFileEditor.Focus();
    }

    private void DeleteFile_Click(object sender, RoutedEventArgs e) => SetDeleteFile(!_deleteFile);

    private void ExternalEditor_Click(object sender, RoutedEventArgs e)
    {
        Result = new ConflictDialogResult { OpenInExternalEditor = true };
        DialogChrome.CloseWithResult(this, true);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_deleteFile)
        {
            Result = new ConflictDialogResult { DeleteFile = true };
            DialogChrome.CloseWithResult(this, true);
            return;
        }

        string content;
        if (_editors.Count > 0)
        {
            var firstUnresolved = _editors.FirstOrDefault(editor => !editor.IsResolved);
            if (firstUnresolved is not null)
            {
                HintText.Text = $"Resolve conflict {firstUnresolved.Number} first — choose Ours, Theirs or Both, or edit its text.";
                firstUnresolved.Editor.Focus();
                firstUnresolved.Editor.BringIntoView();
                return;
            }

            content = BuildContent();
        }
        else
        {
            content = ConflictParser.Normalize(_wholeFileEditor?.Text ?? string.Empty);
        }

        if (ConflictParser.Parse(content).HasConflicts)
        {
            HintText.Text = "The merged result still contains conflict markers. Remove them before saving.";
            return;
        }

        Result = new ConflictDialogResult { Content = content };
        DialogChrome.CloseWithResult(this, true);
    }

    /// <summary>Concatenates common chunks verbatim with each conflict editor's current text.</summary>
    private string BuildContent()
    {
        var builder = new StringBuilder();
        for (var index = 0; index < _document.Chunks.Count; index++)
        {
            var chunk = _document.Chunks[index];
            if (!chunk.IsConflict)
            {
                builder.Append(chunk.Text);
                continue;
            }

            var segment = ConflictParser.Normalize(
                _editorsByIndex.TryGetValue(chunk.Index, out var editor) ? editor.Editor.Text : chunk.RawText);

            // Editing may have dropped the newline that separated this chunk from the next
            // line; restore it so lines never fuse together.
            if (segment.Length > 0 && !segment.EndsWith('\n') && index < _document.Chunks.Count - 1)
            {
                segment += "\n";
            }

            builder.Append(segment);
        }

        return builder.ToString();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogChrome.CloseWithResult(this, false);

    private void FocusInitialEditor()
    {
        var firstUnresolved = _editors.FirstOrDefault(editor => !editor.IsResolved);
        if (firstUnresolved is not null)
        {
            firstUnresolved.Editor.Focus();
            return;
        }

        if (_wholeFileEditor is not null)
        {
            _wholeFileEditor.Focus();
            return;
        }

        SaveButton.Focus();
    }

    // ────────────────────────────── Chrome helpers ──────────────────────────────

    private TextBox CreateEditor(string text, bool readOnly, double minHeight, double maxHeight)
    {
        var editor = new TextBox
        {
            Style = FindStyle("TextBox.Commit"),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Top,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            IsReadOnly = readOnly,
            Text = Display(text)
        };

        if (TryFindResource("Font.Mono") is FontFamily mono)
        {
            editor.FontFamily = mono;
        }

        // TextBox.Commit carries a tall MinHeight for the commit box; per-chunk editors
        // size themselves from their content instead.
        editor.MinHeight = 0;
        editor.Height = Math.Clamp(EstimateHeight(text), minHeight, maxHeight);
        return editor;
    }

    private static double EstimateHeight(string text)
    {
        // ~20px per 12px line, plus the commit box's vertical padding and border.
        var lines = Math.Max(1, text.Split('\n').Length);
        return lines * 20 + 30;
    }

    private Style? FindStyle(string key) => TryFindResource(key) as Style;

    private static string Display(string? text) => ConflictParser.Normalize(text);

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        try
        {
            DragMove();
        }
        catch
        {
            // DragMove can throw when the mouse button is released early.
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            Save_Click(sender, e);
            return;
        }

        if (e.Key != Key.Escape) return;
        e.Handled = true;
        DialogChrome.CloseWithResult(this, false);
    }
}
