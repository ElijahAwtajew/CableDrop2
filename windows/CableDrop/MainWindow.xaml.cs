using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using CableDrop.Models;
using CableDrop.ViewModels;
using Microsoft.Win32;

namespace CableDrop;

public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    private readonly MainViewModel _viewModel;
    private readonly Brush _defaultDropBg = new SolidColorBrush(Color.FromRgb(0x14, 0x19, 0x23));
    private readonly Brush _defaultDropBorder = new SolidColorBrush(Color.FromRgb(0x34, 0x42, 0x5B));
    private readonly Brush _activeDropBg = new SolidColorBrush(Color.FromRgb(0x16, 0x26, 0x42));
    private readonly Brush _activeDropBorder = new SolidColorBrush(Color.FromRgb(0x2D, 0x7F, 0xF9));

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel();
        DataContext = _viewModel;
        SourceInitialized += OnSourceInitialized;
        Closed += OnWindowClosed;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        TryEnableDarkTitleBar();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _viewModel.Dispose();
    }

    private void OnDropZoneDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            DropZoneBorder.Background = _activeDropBg;
            DropZoneBorder.BorderBrush = _activeDropBorder;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnDropZoneDragLeave(object sender, DragEventArgs e)
    {
        ResetDropZoneAppearance();
    }

    private void OnDropZoneDrop(object sender, DragEventArgs e)
    {
        ResetDropZoneAppearance();
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] droppedPaths &&
            droppedPaths.Length > 0)
        {
            _viewModel.EnqueuePaths(droppedPaths);
        }
        e.Handled = true;
    }

    private void ResetDropZoneAppearance()
    {
        DropZoneBorder.Background = _defaultDropBg;
        DropZoneBorder.BorderBrush = _defaultDropBorder;
    }

    private void OnSelectFilesClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Files to Send to iPhone",
            Multiselect = true,
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) == true && dialog.FileNames.Length > 0)
        {
            _viewModel.EnqueuePaths(dialog.FileNames);
        }
    }

    private void OnSelectFoldersClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select Folders to Send to iPhone",
            Multiselect = true
        };

        if (dialog.ShowDialog(this) == true && dialog.FolderNames.Length > 0)
        {
            _viewModel.EnqueuePaths(dialog.FolderNames);
        }
    }

    private void OnChangeFolderClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose Destination Folder for Received Files",
            InitialDirectory = _viewModel.DestinationFolder,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            _viewModel.DestinationFolder = dialog.FolderName;
        }
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        _viewModel.OpenDestinationFolder();
    }

    private void OnReconnectClick(object sender, RoutedEventArgs e)
    {
        _viewModel.ReconnectUsb();
    }

    private void OnOpenServicesClick(object sender, RoutedEventArgs e)
    {
        _viewModel.OpenServicesConsole();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        _viewModel.CancelTransfer();
    }

    private void OnRetryAllClick(object sender, RoutedEventArgs e)
    {
        _viewModel.RetryFailedOrCancelled();
    }

    private void OnRetryItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TransferQueueItem item })
        {
            _viewModel.RetrySingleItem(item);
        }
    }

    private void OnClearCompletedClick(object sender, RoutedEventArgs e)
    {
        _viewModel.ClearCompleted();
    }

    private void TryEnableDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int useDark = 1;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, Marshal.SizeOf<int>());
        }
        catch
        {
            // Ignore on older Windows versions that do not support DWM dark title bars.
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}