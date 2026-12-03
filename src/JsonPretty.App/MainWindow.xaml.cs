using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Search;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Highlighting;
using JsonPretty.App.Editor;
using JsonPretty.App.Localization;
using JsonPretty.App.Services;
using JsonPretty.App.ViewModels;
using JsonPretty.Core;

namespace JsonPretty.App;

public partial class MainWindow : Window
{
    private readonly FoldingManager _outputFolding;
    private readonly ErrorMarkerRenderer _errorMarker;
    private readonly ErrorMarkerRenderer _outputErrorMarker;

    // 코드에서 에디터 내용을 바꿀 때 TextChanged가 다시 뷰모델로 돌아가지 않게 막는다.
    private bool _syncingInput;
    private bool _syncingOutput;
    private readonly SettingsStore _settingsStore = SettingsStore.CreateDefault();
    private readonly AppSettings _settings;

    private MainViewModel Vm => (MainViewModel)DataContext;

    public MainWindow()
    {
        // 테마(색 리소스)는 XAML의 DynamicResource가 찾을 수 있도록 화면을 만들기 전에 적용한다.
        // 언어도 같은 이유로 화면을 만들기 전에 정한다.
        _settings = _settingsStore.Load();
        ThemeService.Initialize(Enum.TryParse<AppTheme>(_settings.Theme, out var theme) ? theme : AppTheme.System);
        Loc.Instance.SetLanguage(Enum.TryParse<AppLanguage>(_settings.Language, out var lang) ? lang : AppLanguage.System);

        InitializeComponent();

        DataContext = new MainViewModel(_settings);
        RestoreLayout(_settings);
        Closing += (_, _) => SaveSettings();

        var highlighting = ThemeService.GetJsonHighlighting();
        InputEditor.SyntaxHighlighting = highlighting;
        OutputEditor.SyntaxHighlighting = highlighting;

        // 테마가 바뀌면 구문 강조 색이 바뀌었으므로 에디터를 다시 그린다.
        ThemeService.Applied += (_, _) =>
        {
            InputEditor.TextArea.TextView.Redraw();
            OutputEditor.TextArea.TextView.Redraw();
        };

        _outputFolding = FoldingManager.Install(OutputEditor.TextArea);

        // Ctrl+F 찾기 (F3 / Shift+F3 다음·이전)
        // 문구는 LocalizedSearchText가 현재 언어로 돌려준다.
        SearchPanel.Install(InputEditor).Localization = LocalizedSearchText.Instance;
        SearchPanel.Install(OutputEditor).Localization = LocalizedSearchText.Instance;

        // 언어가 바뀌면 접기 이름("{ … } 3개 속성")을 새 언어로 다시 만든다.
        Loc.Instance.LanguageChanged += (_, _) =>
        {
            _outputFolding!.Clear();
            JsonFoldingStrategy.Update(_outputFolding, OutputEditor.Document);
        };

        // 다른 프로그램에서 JSON을 복사해 돌아오면 붙여넣기를 제안
        Activated += (_, _) => Vm.CheckClipboard();
        _errorMarker = new ErrorMarkerRenderer(InputEditor.TextArea.TextView);
        _outputErrorMarker = new ErrorMarkerRenderer(OutputEditor.TextArea.TextView);

        // AvalonEdit의 Text는 의존성 속성이 아니라서 코드 비하인드에서 연결한다.
        InputEditor.TextChanged += (_, _) =>
        {
            if (!_syncingInput) Vm.SetInput(InputEditor.Text);
        };
        // 출력 창도 직접 고칠 수 있다. 고친 내용이 새 원본이 된다.
        OutputEditor.TextChanged += (_, _) =>
        {
            if (!_syncingOutput) Vm.SetOutputEdited(OutputEditor.Text);
        };
        Vm.OutputEditValidated += (_, text) =>
        {
            // 입력 창도 같은 내용으로 맞춘다 (스크롤 위치는 유지)
            if (InputEditor.Text != text)
            {
                double v = InputEditor.VerticalOffset, h = InputEditor.HorizontalOffset;
                _syncingInput = true;
                try { InputEditor.Document.Text = text; }
                finally { _syncingInput = false; }
                InputEditor.ScrollToVerticalOffset(v);
                InputEditor.ScrollToHorizontalOffset(h);
            }
            JsonFoldingStrategy.Update(_outputFolding, OutputEditor.Document);
        };
        Vm.InputReplaceRequested += (_, text) =>
        {
            _syncingInput = true; // 바로 뒤에 뷰모델이 다시 정렬하므로 TextChanged는 건너뛴다
            try { InputEditor.Text = text; }
            finally { _syncingInput = false; }
            InputEditor.CaretOffset = 0;
            // 텍스트 교체 직후에는 레이아웃이 끝나지 않아 스크롤이 먹지 않으므로 한 박자 늦춘다.
            Dispatcher.BeginInvoke(() =>
            {
                InputEditor.ScrollToHome();
                InputEditor.ScrollToHorizontalOffset(0);
            }, DispatcherPriority.Loaded);
        };
        Vm.PropertyChanged += OnViewModelPropertyChanged;
        Vm.SettingsRequested += (_, _) => new SettingsWindow { Owner = this, DataContext = Vm }.ShowDialog();

        Loaded += (_, _) =>
        {
            InputEditor.Focus();

            // "JsonPretty.exe 파일.json" 으로 실행하면 그 파일을 연다 (탐색기 연결 프로그램, exe에 끌어다 놓기).
            string[] args = Environment.GetCommandLineArgs();
            if (args.Length > 1 && System.IO.File.Exists(args[1]))
                Vm.LoadFile(args[1]);
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.OutputText):
                // 출력 창에서 직접 고친 경우엔 이미 같은 내용이므로 건드리지 않는다 (커서·스크롤 유지).
                if (OutputEditor.Text == Vm.OutputText) break;
                _syncingOutput = true;
                try { OutputEditor.Text = Vm.OutputText; }
                finally { _syncingOutput = false; }
                JsonFoldingStrategy.Update(_outputFolding, OutputEditor.Document);
                OutputEditor.ScrollToHome();
                break;

            case nameof(MainViewModel.LastError):
                // 출력 창에서 고친 내용의 오류는 출력 창에, 그 밖에는 입력 창에 표시한다.
                var (target, other) = Vm.OutputEdited ? (_outputErrorMarker, _errorMarker) : (_errorMarker, _outputErrorMarker);
                other.SetError(null, 0);
                if (Vm.LastError is { } err)
                    target.SetError(err.Line, err.Column);
                else
                    target.SetError(null, 0);
                break;
        }
    }

    private void RestoreLayout(AppSettings s)
    {
        if (s is { WindowLeft: { } left, WindowTop: { } top, WindowWidth: { } width, WindowHeight: { } height })
        {
            // 모니터 구성이 바뀌어 화면 밖이 되었으면 복원하지 않는다(기본: 화면 가운데).
            var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                                  SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            var saved = new Rect(left, top, width, height);
            var visible = Rect.Intersect(screen, saved);
            if (!visible.IsEmpty && visible.Width >= 100 && visible.Height >= 50)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left;
                Top = top;
                Width = width;
                Height = height;
            }
        }

        if (s.WindowMaximized)
            WindowState = WindowState.Maximized;

        if (s.SplitRatio is { } ratio)
        {
            InputColumn.Width = new GridLength(ratio, GridUnitType.Star);
            OutputColumn.Width = new GridLength(1 - ratio, GridUnitType.Star);
        }
    }

    private void SaveSettings()
    {
        Vm.WriteTo(_settings);

        // 최대화 상태에서도 복원 크기를 저장해야 다음에 최대화를 풀 때 크기가 맞다.
        Rect bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (!bounds.IsEmpty)
        {
            _settings.WindowLeft = bounds.Left;
            _settings.WindowTop = bounds.Top;
            _settings.WindowWidth = bounds.Width;
            _settings.WindowHeight = bounds.Height;
        }
        _settings.WindowMaximized = WindowState == WindowState.Maximized;

        double total = InputColumn.ActualWidth + OutputColumn.ActualWidth;
        if (total > 0)
            _settings.SplitRatio = InputColumn.ActualWidth / total;

        _settingsStore.Save(_settings);
    }

    private static string? GetDroppedFile(DragEventArgs e) =>
        e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files
            ? files[0]
            : null;

    /// <summary>파일을 끌어 오면 복사 커서를 보여 준다. 텍스트 끌어오기는 에디터 기본 동작에 맡긴다.</summary>
    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void Window_PreviewDrop(object sender, DragEventArgs e)
    {
        if (GetDroppedFile(e) is not { } path) return;
        e.Handled = true;
        Activate();
        Vm.LoadFile(path);
    }

    private void OutputTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 탭 안의 콤보박스 등에서 올라온 이벤트는 무시
        if (!ReferenceEquals(e.OriginalSource, OutputTabs)) return;
        Vm.IsTreeTabSelected = OutputTabs.SelectedIndex == 1;
    }

    private void JsonTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e) =>
        Vm.SelectedTreeNode = e.NewValue as JsonTreeNode;

    /// <summary>우클릭한 항목을 먼저 선택해서 메뉴가 그 노드에 대해 동작하게 한다.</summary>
    private void JsonTree_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        while (source is not null and not TreeViewItem)
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        if (source is TreeViewItem item)
        {
            item.IsSelected = true;
            item.Focus();
        }
    }

    private void FoldAll_Click(object sender, RoutedEventArgs e) => JsonFoldingStrategy.SetAll(_outputFolding, folded: true);

    private void UnfoldAll_Click(object sender, RoutedEventArgs e) => JsonFoldingStrategy.SetAll(_outputFolding, folded: false);

    /// <summary>오류 메시지를 클릭하면 오류가 난 창(입력 또는 출력)의 해당 위치로 이동.</summary>
    private void StatusLabel_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (Vm.LastError is not { } error) return;

        TextEditor editor = Vm.OutputEdited ? OutputEditor : InputEditor;
        if (editor == OutputEditor) OutputTabs.SelectedIndex = 0;

        var doc = editor.Document;
        int line = Math.Clamp(error.Line, 1, doc.LineCount);
        var docLine = doc.GetLineByNumber(line);
        int column = Math.Clamp(error.Column, 1, docLine.Length + 1);

        editor.TextArea.ClearSelection();
        editor.TextArea.Caret.Position = new TextViewPosition(line, column);
        editor.ScrollTo(line, column);
        editor.Focus();
    }
}
