using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Documents;
using System.Windows.Input;
using DriveCopy.App.Commands;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;

namespace DriveCopy.App.ViewModels;

public sealed class UserManualViewModel : ViewModelBase
{
    private const string EmbeddedResourceName = "DriveCopy.App.Resources.USER_MANUAL_JA.md";

    private readonly string _rawMarkdown;
    private string _searchText = string.Empty;
    private ManualSectionItem? _selectedSection;
    private FlowDocument _document = new();
    private string _matchCountDisplay = string.Empty;

    public UserManualViewModel(string? markdownOverride = null)
    {
        _rawMarkdown = markdownOverride ?? LoadEmbeddedMarkdown();
        Sections = [];
        CloseCommand = new RelayCommand(() => RequestClose?.Invoke());
        RebuildDocument();
    }

    public ObservableCollection<ManualSectionItem> Sections { get; }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                RebuildDocument();
            }
        }
    }

    public ManualSectionItem? SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (SetProperty(ref _selectedSection, value) && value is not null)
            {
                ScrollToSectionRequested?.Invoke(value);
            }
        }
    }

    public FlowDocument Document
    {
        get => _document;
        private set => SetProperty(ref _document, value);
    }

    public string MatchCountDisplay
    {
        get => _matchCountDisplay;
        private set => SetProperty(ref _matchCountDisplay, value);
    }

    public ICommand CloseCommand { get; }

    public event Action<ManualSectionItem>? ScrollToSectionRequested;
    public event Action? RequestClose;

    private void RebuildDocument()
    {
        var (doc, renderedSections) = MarkdownFlowDocumentRenderer.BuildDocument(_rawMarkdown, SearchText);
        if (renderedSections.Count == 0)
        {
            var emptyPara = new Paragraph(new Run(UiStrings.UserManualNoMatchText));
            emptyPara.SetResourceReference(TextElement.ForegroundProperty, "MutedTextBrush");
            doc.Blocks.Add(emptyPara);
        }

        Document = doc;
        Sections.Clear();
        foreach (var sec in renderedSections)
        {
            Sections.Add(sec);
        }

        MatchCountDisplay = UiStrings.Format(UiStrings.UserManualMatchCountFormat, Sections.Count);
        _selectedSection = Sections.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedSection));
    }

    private static string LoadEmbeddedMarkdown()
    {
        var assembly = typeof(UserManualViewModel).Assembly;
        using var stream = assembly.GetManifestResourceStream(EmbeddedResourceName);
        if (stream is null)
        {
            return $"# {UiStrings.UserManualWindowTitle}\n\n{UiStrings.UserManualLoadErrorText}";
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
