using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;

namespace RevitDllReloadListener
{
    public class DllReloadApp : IExternalApplication
    {
        internal static DllReloadApp Instance { get; private set; }

        private FileSystemWatcher _watcher;
        private UIApplication _uiApp;
        private volatile bool _isListening;
        private volatile bool _reloadRequested;
        private volatile bool _undoPending;
        private DateTime _lastChangeTime = DateTime.MinValue;
        private DateTime _undoPostedTime = DateTime.MinValue;
        private const double DebounceMs = 5000;
        private const double UndoWaitMs = 500;

        // Кнопка "Вкл" — её иконка меняется для индикации статуса
        private PushButton _startBtn;
        private BitmapSource _iconOff;
        private BitmapSource _iconOn;
        private BitmapSource _iconOffSmall;
        private BitmapSource _iconOnSmall;

        internal static readonly string WatchFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Documents", "Revit_Extensions0", "2022", "001_Test2022");

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private const uint WM_NULL = 0x0000;
        private IntPtr _revitHwnd = IntPtr.Zero;

        private static BitmapSource CreateCircleIcon(System.Drawing.Color color, int size)
        {
            int margin = size / 10;
            using (var bmp = new Bitmap(size, size))
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(System.Drawing.Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var brush = new SolidBrush(color))
                    g.FillEllipse(brush, margin, margin, size - margin * 2, size - margin * 2);

                var hbmp = bmp.GetHbitmap();
                try
                {
                    var src = Imaging.CreateBitmapSourceFromHBitmap(
                        hbmp, IntPtr.Zero,
                        System.Windows.Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                    return src;
                }
                finally
                {
                    DeleteObject(hbmp);
                }
            }
        }

        public Result OnStartup(UIControlledApplication application)
        {
            Instance = this;

            // Создаём иконки в UI-потоке (OnStartup вызывается в UI-потоке Revit)
            _iconOff      = CreateCircleIcon(System.Drawing.Color.Gray, 32);
            _iconOn       = CreateCircleIcon(System.Drawing.Color.Red,  32);
            _iconOffSmall = CreateCircleIcon(System.Drawing.Color.Gray, 16);
            _iconOnSmall  = CreateCircleIcon(System.Drawing.Color.Red,  16);

            var dll = Assembly.GetExecutingAssembly().Location;
            var panel = application.CreateRibbonPanel("Слушатель DLL");

            var btnStartData = new PushButtonData(
                "StartDllListener", "Вкл", dll,
                "RevitDllReloadListener.StartListenerCommand")
            {
                ToolTip = $"Включить слушатель DLL\nПапка: {WatchFolder}",
                LargeImage = _iconOff,
                Image = _iconOffSmall
            };

            var btnStopData = new PushButtonData(
                "StopDllListener", "Выкл", dll,
                "RevitDllReloadListener.StopListenerCommand")
            {
                ToolTip = "Выключить слушатель DLL",
                LargeImage = _iconOff,
                Image = _iconOffSmall
            };

            // SplitButton: большая кнопка + стрелка с выпадающим меню
            var splitData = new SplitButtonData("DllListenerSplit", "Слушатель DLL");
            var split = (SplitButton)panel.AddItem(splitData);
            _startBtn = split.AddPushButton(btnStartData);
            split.AddPushButton(btnStopData);

            return Result.Succeeded;
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            StopListener();
            return Result.Succeeded;
        }

        internal void StartListener(UIApplication uiApp)
        {
            if (_isListening) return;
            _uiApp = uiApp;

            if (!Directory.Exists(WatchFolder))
            {
                TaskDialog.Show("Слушатель DLL", $"Папка не найдена:\n{WatchFolder}");
                return;
            }

            _watcher = new FileSystemWatcher(WatchFolder, "reload.trigger")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
                EnableRaisingEvents = true
            };
            _watcher.Changed += OnDllChanged;
            _watcher.Created += OnDllChanged;

            _revitHwnd = uiApp.MainWindowHandle;
            uiApp.Idling += OnIdling;
            _isListening = true;

            if (_startBtn != null)
            {
                _startBtn.LargeImage = _iconOn;
                _startBtn.Image = _iconOnSmall;
            }
        }

        internal void StopListener(UIApplication uiApp = null)
        {
            if (!_isListening) return;

            _watcher?.Dispose();
            _watcher = null;

            var app = uiApp ?? _uiApp;
            if (app != null)
                app.Idling -= OnIdling;

            _uiApp = null;
            _isListening = false;
            _reloadRequested = false;
            _undoPending = false;

            if (_startBtn != null)
            {
                _startBtn.LargeImage = _iconOff;
                _startBtn.Image = _iconOffSmall;
            }
        }

        internal bool IsListening => _isListening;

        private void OnDllChanged(object sender, FileSystemEventArgs e)
        {
            _lastChangeTime = DateTime.Now;
            _reloadRequested = true;

            // Будим message pump Revit без переключения фокуса
            if (_revitHwnd != IntPtr.Zero)
                PostMessage(_revitHwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        }

        private void OnIdling(object sender, IdlingEventArgs e)
        {
            if (!_reloadRequested && !_undoPending) return;

            // Пока ждём — просим Revit вызывать Idling без задержки
            e.SetRaiseWithoutDelay();

            // Шаг 2: undo уже выполнен — запускаем плагин
            if (_undoPending)
            {
                if ((DateTime.Now - _undoPostedTime).TotalMilliseconds < UndoWaitMs) return;
                _undoPending = false;
                if (sender is UIApplication uiApp2)
                    TriggerRepeatLastCommand(uiApp2);
                return;
            }

            // Шаг 1: debounce после изменения DLL
            if ((DateTime.Now - _lastChangeTime).TotalMilliseconds < DebounceMs) return;

            _reloadRequested = false;
            _undoPending = true;
            _undoPostedTime = DateTime.Now;

            // Откат последнего действия перед перезапуском плагина
            if (sender is UIApplication uiAppUndo)
                uiAppUndo.PostCommand(RevitCommandId.LookupPostableCommandId(PostableCommand.Undo));
        }

        private static void TriggerRepeatLastCommand(UIApplication uiApp)
        {
            try
            {
                var asm = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name == "ExtensionManager");

                if (asm == null)
                {
                    TaskDialog.Show("Слушатель DLL", "ExtensionManager не найден в памяти Revit.");
                    return;
                }

                var type = asm.GetType("ExtensionManager.Model.Commands.RepeatLastCommand");
                if (type == null)
                {
                    TaskDialog.Show("Слушатель DLL", "Тип RepeatLastCommand не найден в ExtensionManager.");
                    return;
                }

                var cmd = (IExternalCommand)Activator.CreateInstance(type);

                var ctor = typeof(ExternalCommandData)
                    .GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)
                    .FirstOrDefault();
                if (ctor == null) return;

                var data = (ExternalCommandData)ctor.Invoke(null);
                typeof(ExternalCommandData)
                    .GetProperty("Application", BindingFlags.Public | BindingFlags.Instance)
                    ?.SetValue(data, uiApp);

                string msg = string.Empty;
                cmd.Execute(data, ref msg, null);
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Слушатель DLL — Ошибка", ex.Message);
            }
        }
    }

    [Transaction(TransactionMode.Manual)]
    public class StartListenerCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            var app = DllReloadApp.Instance;
            if (app == null) { message = "DllReloadApp не инициализирован"; return Result.Failed; }

            if (app.IsListening)
            {
                TaskDialog.Show("Слушатель DLL", "Слушатель уже запущен.");
                return Result.Succeeded;
            }

            app.StartListener(commandData.Application);

            if (app.IsListening)
                TaskDialog.Show("Слушатель DLL",
                    $"Слушатель ВКЛЮЧЕН\nПапка: {DllReloadApp.WatchFolder}");

            return Result.Succeeded;
        }
    }

    [Transaction(TransactionMode.Manual)]
    public class StopListenerCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            var app = DllReloadApp.Instance;
            if (app == null) { message = "DllReloadApp не инициализирован"; return Result.Failed; }

            if (!app.IsListening)
            {
                TaskDialog.Show("Слушатель DLL", "Слушатель не был запущен.");
                return Result.Succeeded;
            }

            app.StopListener(commandData.Application);
            TaskDialog.Show("Слушатель DLL", "Слушатель ВЫКЛЮЧЕН");

            return Result.Succeeded;
        }
    }
}
