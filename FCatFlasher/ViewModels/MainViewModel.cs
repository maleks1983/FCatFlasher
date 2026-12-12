using FCatFlasher.Helpers;
using FCatFlasher.Models;
using FCatFlasher.Services;
using FCatFlasher.Services.Workflows;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Media;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Interop;

namespace FCatFlasher.ViewModels
{
/// <summary>
/// Головна ViewModel: координує режими тесту, прошивки, rework, UI-стан, стенд і локальну/API реєстрацію.
/// </summary>
    internal class MainViewModel : INotifyPropertyChanged
    {
        private const int PowerOffBeforeRestartDelayMs = 300;
        private const int BoardInsertPowerOffDelayMs = 300;
        private const int BoardInsertPowerOnDelayMs = 50;
        // private const int BoardRemovalPowerOffDelayMs = 100;
        private const int BuzzerOkDelayMs = 100;
        private const int CycleErrorDelayMs = 2000;
        private const int SerialEntryDebounceDelayMs = 250;
        private const int ReflashUartModeSwitchDelayMs = 400;
        private const int ReflashBoardDetectionPowerOffDelayMs = 50;
        private const int ReflashBoardDetectionStlinkDelayMs = 150;
        private const int ReflashBoardPresenceSettleDelayMs = 500;
        private const string TestRegistrationType = "TEST";
        private const string ProductionRegistrationType = "PRODUCTION";
        private const string ReworkRegistrationType = "REWORK";

        private readonly FirmwareService _firmwareService;
        private readonly TestFirmwareService _testFirmwareService;
        private readonly SerialService _serial;
        private readonly StandController _stand;
        private readonly SettingsService _settingsService = new();
        private readonly ApiService _apiService;
        private readonly FirmwareLibraryGuard _firmwareLibraryGuard;
        // Повний шлях -> SHA-256 прошивок, перевірених за бібліотекою на старті поточного запуску.
        private readonly Dictionary<string, string> _verifiedFirmware = new(StringComparer.OrdinalIgnoreCase);
        private readonly LocalDatabaseService _localDatabaseService;
        private readonly CurrentUser _currentUser;
        private readonly DiagnosticsParser _diagnosticsParser = new();
        private readonly BoxTrackingService _boxTracking = new();
        private readonly UniqueBoardCounter _productionUniqueBoardCounter = new();
        private readonly UniqueBoardCounter _reflashUniqueBoardCounter = new();
        private readonly ProductionFlashWorkflow _productionFlashWorkflow;
        private readonly ReflashWorkflow _reflashWorkflow;
        private readonly TestFirmwareWorkflow _testFirmwareWorkflow;
        private readonly CycleTimerService _cycleTimer = new();
        private readonly FileDialogService _fileDialogs = new();
        private readonly SerialPortDiscoveryService _serialPorts = new();
        private readonly LocalDataTableService _localDataTables;
        private readonly Action<string, string> _showFirmwareErrorDialog;
        private BoardType _boardType = BoardType.Fcat;
        private IReadOnlyList<ReworkSummary>? _globalReworkSummaries;
        private bool _settingsLoaded;
        private string _currentDeviceType = "";
        private string _lastConnectionError = "";
        private bool _stlinkSelectedForRun;
        private bool _skipReflashDiagnosticsReport;
        private bool _skipFlashRegistration;
        private bool _measureBoardCycleTime;
        private bool _singleProductionFlash;
        private bool _testOnlyMode;
        // Test-only loop: the first board is already on the fixture; the next ones are awaited.
        private bool _testOnlyBoardOnFixture;
        // The log of the previous board stays visible until the next board shows up.
        private bool _clearLogOnNextBoard;
        private int _cycleLogStart;
        private bool _startRunTimerOnBoardDetected;
        private bool _startingFlashAfterSerial;
        private bool _retryingProductionBoard;
        // "Заміна плати": одна плата, яка після тесту і прошивки записується замість старої.
        private PendingReplacement? _pendingReplacement;
        // "Додати плату в коробку": одна плата, прошита прошивкою коробки і записана в цю коробку.
        private PendingBoxAddition? _pendingBoxAddition;
        private bool _boxAdditionSaved;
        private readonly object _backgroundSyncLock = new();
        private bool _backgroundSyncRunning;
        private bool _backgroundSyncRequested;
        private bool _loadingData;
        // «Стоп» натиснули, поки прошивка ще перевірялася за бібліотекою: цикл не запускаємо.
        private bool _startCancelled;
        private bool _isClosed;
        private bool _initialized;
        private CancellationTokenSource? _serialEntryCts;
        private CancellationTokenSource? _runCts;
        private Task _runTask = Task.CompletedTask;
        private Task _stopTask = Task.CompletedTask;
        private TaskCompletionSource<bool>? _diagnosticsCompletion;
        private TaskCompletionSource<string>? _serialCompletion;
        private bool _restartCycle;
        private CancellationToken RunToken => _runCts?.Token ?? CancellationToken.None;

        private enum WorkMode
        {
            TestFirmware,
            Production,
            Reflash
        }

        private enum CycleState
        {
            Idle,
            WaitingBoard,
            Testing,
            WaitingSerial,
            WaitingRemove,
            Flashing
        }

        private WorkMode _workMode = WorkMode.Production;
        private WorkMode _footerMode = WorkMode.TestFirmware;
        private CycleState _cycleState = CycleState.Idle;
        private bool _productionBoxActive;
        private int _testedToday;
        private int _flashedToday;
        private int _reflashedToday;

        public ICommand OpenSettingsCommand { get; }
        public ICommand SyncPendingCommand { get; }

        public RelayCommand TestFirmwareCommand { get; }
        public RelayCommand TestOnlyCommand { get; }
        public RelayCommand TestReplacementCommand { get; }
        public RelayCommand AddBoardToBoxCommand { get; }
        public RelayCommand FlashCommand { get; }
        public RelayCommand SingleFlashCommand { get; }
        public RelayCommand ReflashCommand { get; }
        public RelayCommand ReflashTestFirmwareCommand { get; }

        public ICommand DeleteLocalDataRowCommand { get; }
        public ICommand AddBoxBoardCommand { get; }
        public ICommand RefreshComPortsCommand { get; }
        public ICommand BrowseFirmwareCommand { get; }
        public ICommand BrowseG0FirmwareCommand { get; }
        public ICommand BrowseC0FirmwareCommand { get; }
        public ICommand BrowseTestFirmwareDirectoryCommand { get; }
        public ICommand StopCommand { get; }
        public RelayCommand NewProductionBoxCommand { get; }
        public ICommand OpenProductionReportCommand { get; }
        public ICommand OpenReworkReportCommand { get; }

        public ObservableCollection<string> ComPorts { get; } = new();

        private BoxReport? _completedBox;

        public ObservableCollection<LocalDataRow> LocalDataRows { get; } = new();

        private string _localDataHeader1 = "";
        public string LocalDataHeader1
        {
            get => _localDataHeader1;
            set
            {
                _localDataHeader1 = value;
                OnPropertyChanged();
            }
        }

        private string _localDataHeader2 = "";
        public string LocalDataHeader2
        {
            get => _localDataHeader2;
            set
            {
                _localDataHeader2 = value;
                OnPropertyChanged();
            }
        }

        private string _localDataHeader3 = "";
        public string LocalDataHeader3
        {
            get => _localDataHeader3;
            set
            {
                _localDataHeader3 = value;
                OnPropertyChanged();
            }
        }

        private string _localDataHeader4 = "";
        public string LocalDataHeader4
        {
            get => _localDataHeader4;
            set
            {
                _localDataHeader4 = value;
                OnPropertyChanged();
            }
        }

        private string _localDataHeader5 = "";
        public string LocalDataHeader5
        {
            get => _localDataHeader5;
            set
            {
                _localDataHeader5 = value;
                OnPropertyChanged();
            }
        }

        private string _localDataEmptyText = "";
        public string LocalDataEmptyText
        {
            get => _localDataEmptyText;
            set
            {
                _localDataEmptyText = value;
                OnPropertyChanged();
            }
        }

        public string CurrentUserName
        {
            get
            {
                string name = string.IsNullOrWhiteSpace(_currentUser.FullName)
                    ? _currentUser.Username
                    : GetFirstName(_currentUser.FullName);

                return _currentUser.IsOffline ? $"{name} (offline)" : name;
            }
        }

        private static string GetFirstName(string fullName)
        {
            string[] parts = fullName
                .Split(' ', StringSplitOptions.RemoveEmptyEntries);

            return parts.Length >= 2 ? parts[1] : fullName.Trim();
        }

        private string _scannedSerial = "";
        private string _currentBoardSerial = "";

        public event Action<bool>? SerialInputFocusRequested;

        public string ScannedSerial
        {
            get => _scannedSerial;
            set
            {
                _scannedSerial = value;
                OnPropertyChanged();

                if (string.IsNullOrEmpty(_scannedSerial) && !IsSerialInputEnabled)
                    IsSerialInputEnabled = true;

                if (_cycleState == CycleState.WaitingSerial)
                {
                    ScheduleNextStepAfterSerialEntered();
                }
            }
        }

        private bool _isSerialInputEnabled = true;
        public bool IsSerialInputEnabled
        {
            get => _isSerialInputEnabled;
            set
            {
                _isSerialInputEnabled = value;
                OnPropertyChanged();
            }
        }

        private string _selectedComPort = "";
        public string SelectedComPort
        {
            get => _selectedComPort;
            set
            {
                _selectedComPort = value;
                OnPropertyChanged();
                SaveSettings();
            }
        }

        private string _firmwarePath = "firmware.hex";
        public string FirmwarePath
        {
            get => _firmwarePath;
            set
            {
                _firmwarePath = value;
                OnPropertyChanged();
                SaveSettings();
            }
        }

        private string _g0FirmwarePath = "";
        public string G0FirmwarePath
        {
            get => _g0FirmwarePath;
            set
            {
                _g0FirmwarePath = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(G0FirmwareFileName));
                SaveSettings();
            }
        }

        public string G0FirmwareFileName => System.IO.Path.GetFileName(G0FirmwarePath);

        private string _c0FirmwarePath = "";
        public string C0FirmwarePath
        {
            get => _c0FirmwarePath;
            set
            {
                _c0FirmwarePath = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(C0FirmwareFileName));
                SaveSettings();
            }
        }

        public string C0FirmwareFileName => System.IO.Path.GetFileName(C0FirmwarePath);

        private string _reworkOrderId = "";
        private string _reworkProductName = "";
        private int _reworkQuantity;
        public string ReworkOrderId
        {
            get => _reworkOrderId;
            set
            {
                _reworkOrderId = value;
                OnPropertyChanged();
                SaveSettings();
            }
        }

        private string _testFirmwareDirectory = @"D:\";
        public string TestFirmwareDirectory
        {
            get => _testFirmwareDirectory;
            set
            {
                _testFirmwareDirectory = value;
                OnPropertyChanged();
                _testFirmwareService.TestFirmwareDirectory = _testFirmwareDirectory;
                SaveSettings();
            }
        }

        private bool _useNoAccelC0TestFirmware;
        public bool UseNoAccelC0TestFirmware
        {
            get => _useNoAccelC0TestFirmware;
            set
            {
                _useNoAccelC0TestFirmware = value;
                OnPropertyChanged();
                _testFirmwareService.UseNoAccelC0TestFirmware = value;
            }
        }

        private bool _productionFromTasks;
        /// <summary>
        /// «Отримати із завдань»: production takes the product, firmware and quantity from the
        /// task the flasher took on the site instead of manual entry.
        /// </summary>
        public bool ProductionFromTasks
        {
            get => _productionFromTasks;
            set
            {
                _productionFromTasks = value;
                OnPropertyChanged();
                if (!value)
                    ProductionTaskText = string.Empty;
                SaveSettings();
            }
        }

        private string _productionTaskText = string.Empty;
        /// <summary>The site task the current production cycle flashes for.</summary>
        public string ProductionTaskText
        {
            get => _productionTaskText;
            set
            {
                _productionTaskText = value;
                OnPropertyChanged();
            }
        }

        private bool _fastRdp = true;
        /// <summary>Швидкий RDP 0xBB (налаштування): прямий запис FLASH_OPTR замість sendOptionBytesCmd.</summary>
        public bool FastRdp
        {
            get => _fastRdp;
            set
            {
                _fastRdp = value;
                OnPropertyChanged();
                _firmwareService.FastRdp = value;
                SaveSettings();
            }
        }

        private int _fixturePwm;
        /// <summary>PWM стенда (налаштування): SIG / PWM у звіті тесту має бути в межах ±50. 0 — не перевіряти.</summary>
        public int FixturePwm
        {
            get => _fixturePwm;
            set
            {
                _fixturePwm = Math.Max(0, value);
                OnPropertyChanged();
                _diagnosticsParser.FixturePwm = _fixturePwm;
                SaveSettings();
            }
        }

        private string _apiBaseUrl = "";
        public string ApiBaseUrl
        {
            get => _apiBaseUrl;
            set
            {
                _apiBaseUrl = value;
                OnPropertyChanged();
                SaveSettings();
            }
        }

        private bool _isBusy;
        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                _isBusy = value;
                OnPropertyChanged();

                TestFirmwareCommand.RaiseCanExecuteChanged();
                TestOnlyCommand.RaiseCanExecuteChanged();
                TestReplacementCommand.RaiseCanExecuteChanged();
                AddBoardToBoxCommand.RaiseCanExecuteChanged();
                FlashCommand.RaiseCanExecuteChanged();
                SingleFlashCommand.RaiseCanExecuteChanged();
                ReflashCommand.RaiseCanExecuteChanged();
                ReflashTestFirmwareCommand.RaiseCanExecuteChanged();
                NewProductionBoxCommand?.RaiseCanExecuteChanged();
            }
        }

        private string _status = "Idle";
        public string Status
        {
            get => _status;
            set
            {
                _status = value;
                OnPropertyChanged();
            }
        }

        private string _log = "";
        public string Log
        {
            get => _log;
            set
            {
                const int maxLogLength = 131072;
                _log = value.Length <= maxLogLength ? value : value[^maxLogLength..];
                OnPropertyChanged();
            }
        }

        private int _progressValue;
        public int ProgressValue
        {
            get => _progressValue;
            set
            {
                if (_progressValue == value)
                    return;

                _progressValue = Math.Clamp(value, 0, 100);
                OnPropertyChanged();
            }
        }

        private string _footerTitle = "Протестовано за сьогодні:";

        public string FooterTitle
        {
            get => _footerTitle;
            set
            {
                _footerTitle = value;
                OnPropertyChanged();
            }
        }
        private string _firmwareName = string.Empty;

        public string FirmwareName
        {
            get => _firmwareName;
            set
            {
                _firmwareName = value;
                OnPropertyChanged();
                SaveSettings();
            }
        }

        private string _reworkFirmwareName = string.Empty;

        public string ReworkFirmwareName
        {
            get => _reworkFirmwareName;
            set
            {
                _reworkFirmwareName = value;
                OnPropertyChanged();
                SaveSettings();
            }
        }

        private int _boxQuantity;

        public int BoxQuantity
        {
            get => _boxQuantity;
            set
            {
                if (_boxQuantity == value)
                    return;

                _boxQuantity = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BoxQuantityText));
                SaveSettings();
            }
        }

        public string BoxQuantityText
        {
            get => BoxQuantity == 0
                ? string.Empty
                : BoxQuantity.ToString(CultureInfo.InvariantCulture);
        }

        public int FlashedToday
        {
            get => _footerMode switch
            {
                WorkMode.TestFirmware => _testedToday,
                WorkMode.Reflash => _reflashedToday,
                _ => _flashedToday
            };
        }

        public int UniqueFlashedSinceStart
        {
            get => _footerMode switch
            {
                WorkMode.Reflash => _reflashUniqueBoardCounter.Count,
                WorkMode.Production => _productionUniqueBoardCounter.Count,
                _ => 0
            };
        }

        private string _runElapsedText = "00:00:00";

        public string RunElapsedText
        {
            get => _runElapsedText;
            set
            {
                if (_runElapsedText == value)
                    return;

                _runElapsedText = value;
                OnPropertyChanged();
            }
        }

        public MainViewModel(
            ApiService apiService,
            LocalDatabaseService localDatabaseService,
            CurrentUser currentUser,
            FirmwareService? firmwareService = null,
            SerialService? serialService = null,
            Action<string, string>? showFirmwareErrorDialog = null)
        {
            _showFirmwareErrorDialog = showFirmwareErrorDialog ?? MainViewModelHelpers.ShowTestErrorDialog;
            _firmwareService = firmwareService ?? new FirmwareService();
            _serial = serialService ?? new SerialService();
            _apiService = apiService;
            _localDatabaseService = localDatabaseService;
            _currentUser = currentUser;
            _testFirmwareService = new TestFirmwareService(_firmwareService);
            _firmwareLibraryGuard = new FirmwareLibraryGuard(
                () => _apiService.LoadFirmwareLibrary(), FirmwareLibraryGuard.DefaultCachePath);
            _stand = new StandController(_serial);
            _localDataTables = new LocalDataTableService(_localDatabaseService, _boxTracking);
            _productionFlashWorkflow = new ProductionFlashWorkflow(
                _stand.SendCommand,
                _stand.SetStlinkModeAndEnsurePowerOn,
                StartProductionFlashing);
            _reflashWorkflow = new ReflashWorkflow(
                _stand.SendCommand,
                StartReflashFlashing);
            _testFirmwareWorkflow = new TestFirmwareWorkflow(
                () => _cycleState = CycleState.Flashing,
                () => _cycleState = CycleState.WaitingRemove,
                value => Status = value,
                value => ProgressValue = value,
                value => Log += value,
                value => _currentDeviceType = value,
                EnsureStlinkReady,
                GetDeviceTypeWithRetry,
                IsKnownDeviceType,
                FlashAutoTestFirmwareWithRetry,
                TestFirmwareFailed,
                _stand.SendCommand,
MainViewModelHelpers.ShowTestErrorDialog,
                RegisterDeviceInDatabase,
                WaitBoardRemoved,
                WaitBoardRemovedAfterError);

            TestFirmwareCommand = new RelayCommand(
                async () =>
                {
                    if (!SelectBoardType()) return;
                    if (!EnsureConnected())
                        return;

                    _workMode = WorkMode.TestFirmware;
                    _stlinkSelectedForRun = false;
                    _startRunTimerOnBoardDetected = true;
                    ResetRunTimer();
                    await StartFullCycle();
                },
                () => !IsBusy
            );

            TestOnlyCommand = new RelayCommand(
                async () =>
                {
                    if (!SelectBoardType()) return;
                    if (!EnsureConnected())
                        return;

                    _workMode = WorkMode.TestFirmware;
                    _testOnlyMode = true;
                    _testOnlyBoardOnFixture = true;
                    _stlinkSelectedForRun = false;
                    ResetRunTimer();
                    StartRunTimer();
                    await StartFullCycle();
                },
                () => !IsBusy
            );

            TestReplacementCommand = new RelayCommand(
                async () =>
                {
                    if (SelectBoardType())
                        await StartBoardReplacement();
                },
                () => !IsBusy);

            AddBoardToBoxCommand = new RelayCommand(
                async () => await StartBoxAddition(null),
                () => !IsBusy);

            FlashCommand = new RelayCommand(
                async () =>
                {
                    if (ProductionFromTasks
                            ? !await RequestProductionTaskData()
                            : !RequestProductionStartData())
                        return;

                    if (!await VerifyFirmwareInLibrary("Виробнича прошивка", FirmwarePath))
                        return;

                    if (!EnsureConnected())
                        return;

                    _workMode = WorkMode.Production;
                    _retryingProductionBoard = false;
                    _stlinkSelectedForRun = false;
                    _productionBoxActive = true;
                    ResetProductionBoxTimer();
                    _startRunTimerOnBoardDetected = true;
                    ResetUniqueFlashedCounter();
                    LoadLocalDataForCurrentTab();
                    await StartFullCycle();
                },
                () => !IsBusy
            );

            // Без реєстрації на сервері: тут пробують нові прошивки, яких ще немає в бібліотеці.
            SingleFlashCommand = new RelayCommand(
                async () =>
                {
                    if (!EnsureConnected())
                        return;

                    _workMode = WorkMode.Production;
                    _singleProductionFlash = true;
                    _skipFlashRegistration = true;
                    _measureBoardCycleTime = true;
                    _startRunTimerOnBoardDetected = true;
                    _stlinkSelectedForRun = false;
                    ResetRunTimer();

                    try
                    {
                        await StartFullCycle();
                    }
                    finally
                    {
                        _singleProductionFlash = false;
                        _skipFlashRegistration = false;
                        _measureBoardCycleTime = false;
                    }
                },
                () => !IsBusy
            );

            ReflashCommand = new RelayCommand(
                async () =>
                {
                    if (!await RequestOrderId())
                        return;

                    if (!await VerifyFirmwareInLibrary("Перепрошивка", C0FirmwarePath, G0FirmwarePath))
                        return;

                    if (!EnsureConnected())
                        return;

                    _workMode = WorkMode.Reflash;
                    _stlinkSelectedForRun = false;
                    ResetUniqueFlashedCounter();
                    _startRunTimerOnBoardDetected = true;
                    ResetRunTimer();
                    await StartFullCycle();
                },
                () => !IsBusy
            );

            // Без реєстрації на сервері, тому, як і одинична прошивка, без перевірки за бібліотекою.
            ReflashTestFirmwareCommand = new RelayCommand(
                async () =>
                {
                    if (!EnsureConnected())
                        return;

                    _workMode = WorkMode.Reflash;
                    _skipReflashDiagnosticsReport = true;
                    _skipFlashRegistration = true;
                    _stlinkSelectedForRun = false;
                    _startRunTimerOnBoardDetected = true;
                    ResetRunTimer();

                    try
                    {
                        await StartFullCycle();
                    }
                    finally
                    {
                        _skipReflashDiagnosticsReport = false;
                        _skipFlashRegistration = false;
                    }
                },
                () => !IsBusy
            );

            DeleteLocalDataRowCommand = new RelayCommand<LocalDataRow>(DeleteLocalDataRow);
            AddBoxBoardCommand = new RelayCommand<LocalDataRow>(async row => await AddBoardToBoxFromRow(row));
            RefreshComPortsCommand = new RelayCommand(RefreshComPorts);
            BrowseFirmwareCommand = new RelayCommand(BrowseFirmware);
            BrowseG0FirmwareCommand = new RelayCommand(BrowseG0Firmware);
            BrowseC0FirmwareCommand = new RelayCommand(BrowseC0Firmware);
            BrowseTestFirmwareDirectoryCommand = new RelayCommand(BrowseTestFirmwareDirectory);
            OpenSettingsCommand = new RelayCommand(OpenSettings);
            SyncPendingCommand = new RelayCommand(async () => await SyncPendingData(), () => !IsBusy);
            StopCommand = new RelayCommand(async () => await StopAll());
            NewProductionBoxCommand = new RelayCommand(
                CompleteCurrentProductionBoxByOperator,
                () => !IsBusy && _boxTracking.HasCurrentBox);
            OpenProductionReportCommand = new RelayCommand(() => OpenReportWindow(isReworkReport: false));
            OpenReworkReportCommand = new RelayCommand(() => OpenReportWindow(isReworkReport: true));

            _cycleTimer.RunElapsedChanged += value => RunElapsedText = value;
            _serial.DataReceived += OnDataReceived;

            RefreshComPorts();
            LoadSettings();
            LoadOfflineData("");
            var savedBox = _localDatabaseService.LoadProductionBox(_currentUser.Id);
            if (savedBox != null)
            {
                _boxTracking.Restore(savedBox);
                if (_boxTracking.HasCurrentBox)
                {
                    FirmwareName = savedBox.FirmwareName;
                    BoxQuantity = savedBox.BoxQuantity;
                    _productionBoxActive = true;
                    Log += $"Відновлено коробку №{savedBox.BoxNumber}: {savedBox.SerialNumbers.Count} шт.\n";
                }
            }
            LoadLocalDataForCurrentTab();
            _settingsLoaded = true;
        }

        public async Task InitializeAsync()
        {
            if (_currentUser.IsOffline || _isClosed || _initialized)
                return;
            _initialized = true;
            _loadingData = true;
            IsBusy = true;
            try
            {
                await RefreshApiDataAsync();
                if (!_isClosed)
                {
                    LoadLocalDataForCurrentTab();
                    ScheduleBackgroundSync();
                }
            }
            catch (Exception ex)
            {
                if (!_isClosed)
                    LoadOfflineData("API ERROR: " + ex.Message);
            }
            finally
            {
                _loadingData = false;
                IsBusy = false;
            }
        }

        private long _reworkTaskId;
        public long ReworkTaskId
        {
            get => _reworkTaskId;
            private set
            {
                _reworkTaskId = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ReworkTaskIdText));
            }
        }

        public string ReworkTaskIdText => ReworkTaskId > 0
            ? ReworkTaskId.ToString(CultureInfo.InvariantCulture)
            : string.Empty;

        public string ReworkProductName
        {
            get => _reworkProductName;
            private set
            {
                _reworkProductName = value;
                OnPropertyChanged();
            }
        }

        public int ReworkQuantity
        {
            get => _reworkQuantity;
            private set
            {
                _reworkQuantity = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ReworkQuantityText));
            }
        }

        public string ReworkQuantityText => ReworkQuantity > 0
            ? ReworkQuantity.ToString(CultureInfo.InvariantCulture)
            : string.Empty;

        /// <summary>
        /// Відкриває вікно налаштувань із поточним ViewModel як DataContext.
        /// </summary>
        private void OpenSettings()
        {
            var window = new SettingsWindow
            {
                DataContext = this,
                Owner = Application.Current.MainWindow
            };

            window.ShowDialog();
        }

        private string _syncRejectionText = string.Empty;

        /// <summary>
        /// Попередження, що сервер не прийняв записи (HTTP 422 або 400); порожнє після успішної
        /// синхронізації. Це не модальне вікно: фонова синхронізація йде під час циклу, і сканер
        /// серійників закрив би вікно та загубив номер.
        /// </summary>
        public string SyncRejectionText
        {
            get => _syncRejectionText;
            private set
            {
                _syncRejectionText = value;
                OnPropertyChanged();
            }
        }

        private static bool IsServerRejection(string message) =>
            message.Contains("HTTP 422") || message.Contains("HTTP 400");

        /// <summary>
        /// Синхронізує локально збережені реєстрації та коробки з API.
        /// </summary>
        private async Task SyncPendingData()
        {
            if (_loadingData || IsBusy)
                return;
            if (_currentUser.IsOffline)
            {
                Log += "SYNC ERROR: користувач увійшов offline. Увійдіть через API і повторіть синхронізацію.\n";
                return;
            }

            _loadingData = true;
            IsBusy = true;
            try
            {
                await Task.Run(() => _localDatabaseService.SyncPending(_apiService));
                SyncRejectionText = string.Empty;
                await RefreshApiDataAsync();
                LoadLocalDataForCurrentTab();
                Log += "=== SYNC: локальні дані синхронізовано з основною базою ===\n";
            }
            catch (Exception ex)
            {
                LoadLocalDataForCurrentTab();
                Log += "SYNC ERROR: " + ex.Message + "\n";
                if (IsServerRejection(ex.Message))
                {
                    SyncRejectionText = ex.Message;
                    MessageBox.Show(ex.Message, "Сервер не прийняв частину записів",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            finally
            {
                _loadingData = false;
                IsBusy = false;
            }
        }

        /// <summary>
        /// Відкриває звіт для виробничих або rework-операцій.
        /// </summary>
        private void ScheduleBackgroundSync()
        {
            if (_currentUser.IsOffline || _isClosed)
                return;

            lock (_backgroundSyncLock)
            {
                _backgroundSyncRequested = true;

                if (_backgroundSyncRunning)
                    return;

                _backgroundSyncRunning = true;
            }

            _ = Task.Run(BackgroundSyncLoop);
        }

        private void BackgroundSyncLoop()
        {
            while (TakeBackgroundSyncRequest())
            {
                try
                {
                    _localDatabaseService.SyncPending(_apiService);
                    Application.Current.Dispatcher.BeginInvoke(() => SyncRejectionText = string.Empty);
                    IReadOnlyList<ReworkSummary>? globalReworks =
                        _apiService.LoadReworkSummaries(DateTime.Today);
                    Application.Current.Dispatcher.BeginInvoke(() =>
                    {
                        _globalReworkSummaries = globalReworks;
                        LoadLocalDataForCurrentTab();
                    });
                }
                catch (Exception ex)
                {
                    Application.Current.Dispatcher.BeginInvoke(() =>
                    {
                        Log += "SYNC BACKGROUND ERROR: " + ex.Message + "\n";
                        if (IsServerRejection(ex.Message))
                            SyncRejectionText = ex.Message;
                    });

                    break;
                }
            }

            bool restart;

            lock (_backgroundSyncLock)
            {
                _backgroundSyncRunning = false;
                restart = _backgroundSyncRequested;
            }

            if (restart)
                ScheduleBackgroundSync();
        }

        private bool TakeBackgroundSyncRequest()
        {
            lock (_backgroundSyncLock)
            {
                if (!_backgroundSyncRequested)
                    return false;

                _backgroundSyncRequested = false;
                return true;
            }
        }

        private void OpenReportWindow(bool isReworkReport)
        {
            var window = new global::FCatFlasher.ReportWindow(_localDatabaseService, isReworkReport)
            {
                Owner = Application.Current.MainWindow
            };

            window.ShowDialog();
        }

        /// <summary>
        /// Перемикає режим лічильника у футері відповідно до активної вкладки.
        /// </summary>
        public void SetFooterMode(string? tabHeader)
        {
            switch (tabHeader)
            {
                case "Тестова прошивка":
                    _footerMode = WorkMode.TestFirmware;
                    FooterTitle = "Протестовано за сьогодні:";
                    break;

                case "Перепрошивка":
                    _footerMode = WorkMode.Reflash;
                    FooterTitle = "Перепрошито за сьогодні:";
                    break;

                default:
                    _footerMode = WorkMode.Production;
                    FooterTitle = "Прошито за сьогодні:";
                    break;
            }

            OnPropertyChanged(nameof(FlashedToday));
            LoadLocalDataForCurrentTab();
        }

        /// <summary>
        /// Запитує номер замовлення для rework-режиму та оновлює пов'язані дані.
        /// </summary>
        private async Task<bool> RequestOrderId()
        {
            if (IsBusy || _isClosed)
                return false;
            _loadingData = true;
            IsBusy = true;
            try
            {
                return await RequestOrderIdCore();
            }
            finally
            {
                _loadingData = false;
                IsBusy = false;
            }
        }

        private async Task<bool> RequestOrderIdCore()
        {
            IReadOnlyList<ReworkOrderInfo> orders;
            try
            {
                orders = await Task.Run(_apiService.LoadActiveReworkTasks);
                if (_isClosed)
                    return false;
            }
            catch (Exception ex)
            {
                if (_isClosed)
                    return false;
                Log += "ORDER LIST API ERROR: " + ex.Message + "\n";
                MessageBox.Show("Не вдалося завантажити отримані задачі на перепрошивку.",
                    "Перепрошивка", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }

            if (orders.Count == 0)
            {
                MessageBox.Show("У вас немає активних отриманих задач на перепрошивку.",
                    "Перепрошивка", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }

            var window = new OrderIdWindow(orders, ReworkOrderId, ReworkFirmwareName)
            {
                Owner = Application.Current.MainWindow
            };

            if (window.ShowDialog() != true)
                return false;

            _boardType = window.BoardType;
            _diagnosticsParser.BoardType = _boardType.DisplayName();
            _testFirmwareService.BoardType = _boardType;

            ReworkTaskId = window.BoxId ?? window.TaskId;
            ReworkOrderId = window.OrderId;
            ReworkProductName = window.ProductName;
            ReworkQuantity = window.Quantity;
            ReworkFirmwareName = window.FirmwareName;
            try
            {
                long? c0Id = window.C0FirmwareId;
                long? g0Id = window.G0FirmwareId;
                string c0Name = window.C0FirmwareName;
                string g0Name = window.G0FirmwareName;
                var paths = await Task.Run(() => (
                    C0: c0Id.HasValue ? _apiService.DownloadFirmware(c0Id.Value, c0Name) : string.Empty,
                    G0: g0Id.HasValue ? _apiService.DownloadFirmware(g0Id.Value, g0Name) : string.Empty));
                if (_isClosed)
                    return false;
                C0FirmwarePath = paths.C0;
                G0FirmwarePath = paths.G0;
            }
            catch (Exception ex)
            {
                if (_isClosed)
                    return false;
                Log += "FIRMWARE DOWNLOAD ERROR: " + ex.Message + "\n";
                MessageBox.Show("Не вдалося завантажити файл прошивки з бази.",
                    "Перепрошивка", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
            return true;
        }

        /// <summary>
        /// Перевіряє стартові дані виробничого циклу: назву прошивки та кількість у коробці.
        /// </summary>
        private bool RequestProductionStartData()
        {
            var window = new ProductionStartWindow(
                FirmwareName,
                BoxQuantity,
                _boxTracking.CurrentBoxNumber,
                _boxTracking.CurrentBoxCount)
            {
                Owner = Application.Current.MainWindow
            };

            if (window.ShowDialog() != true)
                return false;

            _boardType = window.BoardType;
            _diagnosticsParser.BoardType = _boardType.DisplayName();
            _testFirmwareService.BoardType = _boardType;

            if (window.StartMode == global::FCatFlasher.ProductionBoxStartMode.StartNew &&
                !CompleteCurrentProductionBox(showDialog: false))
                return false;

            FirmwareName = window.FirmwareName;
            BoxQuantity = window.BoxQuantity;
            return true;
        }

        /// <summary>
        /// «Отримати із завдань»: loads the production task taken on the site, downloads its
        /// firmware from the library and fills the name and box quantity from it.
        /// </summary>
        private async Task<bool> RequestProductionTaskData()
        {
            if (IsBusy || _isClosed)
                return false;

            ProductionTaskInfo? task;
            _loadingData = true;
            IsBusy = true;
            try
            {
                task = await Task.Run(_apiService.LoadActiveProductionTask);
            }
            catch (Exception ex)
            {
                if (!_isClosed)
                {
                    Log += "PRODUCTION TASK API ERROR: " + ex.Message + "\n";
                    MessageBox.Show("Не вдалося завантажити завдання з сайту.",
                        "Прошивка", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                return false;
            }
            finally
            {
                _loadingData = false;
                IsBusy = false;
            }
            if (_isClosed)
                return false;

            if (task == null)
            {
                MessageBox.Show("У вас немає взятого завдання продакшну. Візьміть його на сайті (Головна → Моя зміна → «Взяти»).",
                    "Прошивка", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }

            var files = new List<(long Id, string Name)>();
            if (task.C0FirmwareId.HasValue)
                files.Add((task.C0FirmwareId.Value, task.C0FirmwareName));
            if (task.G0FirmwareId.HasValue)
                files.Add((task.G0FirmwareId.Value, task.G0FirmwareName));
            if (files.Count == 0)
            {
                MessageBox.Show($"У продукту «{task.ProductName}» немає прошивки в бібліотеці. Зверніться до адміністратора.",
                    "Прошивка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            BoardType? boardType = string.IsNullOrWhiteSpace(task.BoardTypeName)
                ? null
                : task.BoardTypeName.Contains("FCAT2", StringComparison.OrdinalIgnoreCase) ? BoardType.Fcat2 : BoardType.Fcat;
            var window = new ProductionStartWindow(
                task.ProductName,
                task.Quantity,
                _boxTracking.CurrentBoxNumber,
                _boxTracking.CurrentBoxCount)
            {
                Owner = Application.Current.MainWindow
            };
            window.UseTask(task.DisplayName, files.Select(file => file.Name).ToList(), boardType);

            if (window.ShowDialog() != true)
                return false;

            _boardType = window.BoardType;
            _diagnosticsParser.BoardType = _boardType.DisplayName();
            _testFirmwareService.BoardType = _boardType;

            (long firmwareId, string firmwareFile) = files[Math.Min(window.TaskFirmwareIndex, files.Count - 1)];
            string path;
            _loadingData = true;
            IsBusy = true;
            try
            {
                path = await Task.Run(() => _apiService.DownloadFirmware(firmwareId, firmwareFile));
            }
            catch (Exception ex)
            {
                if (!_isClosed)
                {
                    Log += "FIRMWARE DOWNLOAD ERROR: " + ex.Message + "\n";
                    MessageBox.Show("Не вдалося завантажити файл прошивки з бази.",
                        "Прошивка", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                return false;
            }
            finally
            {
                _loadingData = false;
                IsBusy = false;
            }
            if (_isClosed)
                return false;

            if (window.StartMode == global::FCatFlasher.ProductionBoxStartMode.StartNew &&
                !CompleteCurrentProductionBox(showDialog: false))
                return false;

            FirmwarePath = path;
            FirmwareName = task.ProductName;
            BoxQuantity = task.Quantity;
            ProductionTaskText = task.DisplayName;
            Log += $"=== TASK: {task.DisplayName} · {firmwareFile} ===\n";
            return true;
        }

        /// <summary>Replaces the board type dialog (tests: a modal window cannot be answered there).</summary>
        internal Func<BoardType?>? BoardTypeSelector { get; set; }

        private bool SelectBoardType()
        {
            if (BoardTypeSelector != null)
            {
                BoardType? selected = BoardTypeSelector();
                if (selected == null)
                    return false;
                _boardType = selected.Value;
            }
            else
            {
                var window = new BoardTypeWindow(_boardType) { Owner = Application.Current.MainWindow };
                if (window.ShowDialog() != true)
                    return false;

                _boardType = window.SelectedBoardType;
            }

            _diagnosticsParser.BoardType = _boardType.DisplayName();
            _testFirmwareService.BoardType = _boardType;
            Log += $"=== BOARD: {_boardType.DisplayName()} ===\n";
            return true;
        }

        /// <summary>
        /// Оновлює список доступних COM-портів і підтримує поточний вибір валідним.
        /// </summary>
        private void RefreshComPorts()
        {
            ComPorts.Clear();

            foreach (string port in _serialPorts.GetPortNames())
                ComPorts.Add(port);

            if (ComPorts.Count > 0 && string.IsNullOrWhiteSpace(SelectedComPort))
                SelectedComPort = ComPorts[0];

        }

        private void BrowseFirmware()
        {
            string? path = _fileDialogs.BrowseFirmwareFile();

            if (path != null)
                FirmwarePath = path;
        }

        private void BrowseG0Firmware()
        {
            string? path = _fileDialogs.BrowseFirmwareFile();

            if (path != null)
                G0FirmwarePath = path;
        }

        private void BrowseC0Firmware()
        {
            string? path = _fileDialogs.BrowseFirmwareFile();

            if (path != null)
                C0FirmwarePath = path;
        }

        private void BrowseTestFirmwareDirectory()
        {
            string? path = _fileDialogs.BrowseTestFirmwareDirectory(TestFirmwareDirectory);

            if (path != null)
                TestFirmwareDirectory = path;
        }

        /// <summary>
        /// Гарантує відкрите UART-з'єднання зі стендом перед запуском команд.
        /// </summary>
        private bool EnsureConnected()
        {
            if (_serial.IsOpen)
                return true;

            if (string.IsNullOrWhiteSpace(SelectedComPort))
            {
                Status = "No COM";
                Log += "COM port not selected\n";
                return false;
            }

            try
            {
                _serial.Open(SelectedComPort, _boardType.SerialBaudRate());

                Status = "Connected";
                Log += $"Connected to {SelectedComPort}\n";

                return true;
            }
            catch (Exception ex)
            {
                Status = "COM Error";
                Log += "ERROR: " + ex.Message + "\n";
                return false;
            }
        }

        private string GetCurrentBoardSerial()
        {
            string serial = !string.IsNullOrWhiteSpace(_currentBoardSerial)
                ? _currentBoardSerial
                : _pendingBoxAddition?.Serial ?? _pendingReplacement?.NewSerial ?? ScannedSerial.Trim();

            if (_boardType == BoardType.Fcat2)
                serial = NormalizeFcat2Serial(serial);

            // D111111 (плата без серійника) записується як є; унікальність таких плат —
            // за MCU (UniqueBoardCounter і унікальний індекс у LocalDatabaseService).
            return _workMode == WorkMode.Reflash
                ? serial.Trim()
                : serial;
        }

        private static string NormalizeFcat2Serial(string serial)
        {
            string compact = new string(serial.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
            return compact.Length == 8 && compact[0] == 'V'
                ? $"V {compact[1..]}"
                : serial.Trim();
        }

        /// <summary>
        /// Запускає таймер загального часу циклу.
        /// </summary>
        private void StartRunTimer()
        {
            _cycleTimer.StartRunTimer();
        }

        private void ResetRunTimer()
        {
            _cycleTimer.ResetRunTimer();
        }

        private void ResetProductionBoxTimer()
        {
            _cycleTimer.ResetProductionBoxTimer();
        }

        /// <summary>
        /// Стартує вимір часу виробничої коробки один раз для активного циклу.
        /// </summary>
        private void StartProductionBoxTimerIfNeeded()
        {
            if (_cycleTimer.StartProductionBoxTimerIfNeeded(_workMode == WorkMode.Production))
                _startRunTimerOnBoardDetected = false;
        }

        private void StopRunTimer()
        {
            _cycleTimer.StopRunTimer();
        }

        /// <summary>
        /// Скидає дані поточної плати перед новим циклом.
        /// </summary>
        private void ResetCycleData()
        {
            if (!_retryingProductionBoard)
                _currentBoardSerial = "";
            _cycleTimer.ResetBoardCycle();
            _lastConnectionError = "";
            _startingFlashAfterSerial = false;
            _serialEntryCts?.Cancel();
            _serialEntryCts?.Dispose();
            _serialEntryCts = null;
            IsSerialInputEnabled = true;

            _diagnosticsParser.Reset();

            try
            {
                _serial.ClearBuffers();
            }
            catch
            {
            }
        }

        /// <summary>
        /// Готує стан UI та запускає повний робочий цикл до зупинки або завершення.
        /// </summary>
        private async Task StartFullCycle()
        {
            if (IsBusy || _isClosed)
                return;

            _runCts = new CancellationTokenSource();
            _stand.RunCancellationToken = _runCts.Token;
            _firmwareService.RunCancellationToken = _runCts.Token;
            IsBusy = true;
            _runTask = RunCyclesAsync(_runCts.Token);
            await _runTask;
        }

        private async Task RunCyclesAsync(CancellationToken cancellationToken)
        {
            try
            {
                do
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _restartCycle = false;
                    // Not cleared here: the operator still reads the previous board's log while
                    // the next one is put on; it is cleared when the next board shows up.
                    _cycleLogStart = Log.Length;
                    _clearLogOnNextBoard = true;
                    ProgressValue = 0;
                    _cycleState = CycleState.WaitingBoard;
                    ResetCycleData();

                    if (_workMode == WorkMode.Production || _workMode == WorkMode.Reflash)
                        SerialInputFocusRequested?.Invoke(false);

                    // Test-only runs in a loop until "Стоп": the first board is tested at once,
                    // then each next one after it was put on the fixture (WaitBoardInserted).
                    if (_testOnlyMode && _testOnlyBoardOnFixture)
                    {
                        _testOnlyBoardOnFixture = false;
                        await StartTest();
                    }
                    else
                        await StartModeCycle();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                while (_restartCycle);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Status = "Stopped";
                Log += "=== ЗУПИНЕНО ===\n";
            }
            catch (FirmwareNotVerifiedException ex)
            {
                Status = "Firmware error";
                Log += "FIRMWARE CHECK ERROR: " + ex.Message + "\n";
            }
            catch (RegistrationException ex)
            {
                Status = "Registration error";
                Log += "ERROR: " + ex.Message + "\n" + ex.InnerException?.Message + "\n";
            }
            catch (Exception ex)
            {
                Status = "Error";
                Log += "ERROR: " + ex.Message + "\n";
            }
            finally
            {
                // Keep start commands disabled until the native operation and shutdown finish.
                _cycleState = CycleState.Idle;
                _serialEntryCts?.Cancel();
                _diagnosticsCompletion = null;
                _serialCompletion = null;
                try
                {
                    await _stand.StopAsync();
                }
                catch (Exception ex)
                {
                    Log += "STOP ERROR: " + ex.Message + "\n";
                }
                StopRunTimer();
                _testOnlyMode = false;
                _stlinkSelectedForRun = false;
                _retryingProductionBoard = false;
                _runCts?.Dispose();
                _runCts = null;
                IsSerialInputEnabled = true;
                IsBusy = false;
            }
        }

        /// <summary>
        /// У виробничому режимі плата вже встановлена; інші режими очікують її через ST-LINK.
        /// </summary>
        private async Task StartModeCycle()
        {
            if (_workMode == WorkMode.Production)
            {
                Log += "=== Плата вже на стенді, очікування плати пропущено ===\n";
                await PrepareProductionWithDetectedMcu();
                return;
            }

            await StartStlinkBoardDetectionCycle();
        }

        /// <summary>
        /// Перемикає стенд у ST-LINK режим і запускає очікування появи плати.
        /// </summary>
        private async Task StartStlinkBoardDetectionCycle()
        {
            if (!_stlinkSelectedForRun)
            {
                if (_workMode == WorkMode.Reflash)
                    await PrepareReflashBoardDetectionAttempt();
                else
                    await _stand.PowerCycleToStlinkMode();

                _stlinkSelectedForRun = true;
            }

            await WaitBoardInserted();
        }

        /// <summary>
        /// Чекає плату на стенді, періодично подаючи живлення і перевіряючи зв'язок.
        /// </summary>
        private async Task WaitBoardInserted()
        {
            Status = "Waiting board";

            while (_cycleState == CycleState.WaitingBoard)
            {
                if (!_stand.IsPowerOn)
                    await _stand.SendCommand("POWER_ON", BoardInsertPowerOnDelayMs, enforceMinimumDelay: false);

                if (_cycleState != CycleState.WaitingBoard)
                    return;

                bool present = await _firmwareService.CheckConnection();
                RunToken.ThrowIfCancellationRequested();

                if (present)
                {
                    _lastConnectionError = "";
                    ProgressValue = 20;
                    ClearPreviousBoardLog();
                    Log += "Плату знайдено\n";
                    _cycleTimer.MarkBoardStarted();

                    if (_startRunTimerOnBoardDetected)
                    {
                        StartRunTimer();
                        _startRunTimerOnBoardDetected = false;

                        if (_workMode == WorkMode.Production)
                            _cycleTimer.MarkProductionBoxTimerStarted();
                    }

                    if (_measureBoardCycleTime && !_cycleTimer.IsRunning)
                        StartRunTimer();

                    if (_workMode == WorkMode.TestFirmware)
                    {
                        if (_testOnlyMode)
                        {
                            await StartTest();
                            return;
                        }

                        await FlashOnlyTestFirmware();
                        return;
                    }

                    if (_workMode == WorkMode.Reflash)
                    {
                        await PrepareReflashWithTestFirmware();
                        return;
                    }

                    Log += "ERROR: Unknown work mode\n";
                    RequestStop();
                    return;
                }

                LogConnectionErrorIfChanged();
                await CycleBoardPowerWhileWaiting();
            }
        }

        /// <summary>
        /// Готує виробничий сценарій після виявлення плати або після пропуску очікування.
        /// </summary>
        private async Task PrepareProductionWithDetectedMcu()
        {
            try
            {
                _cycleState = CycleState.Flashing;
                _currentDeviceType = string.Empty;

                StartProductionBoxTimerIfNeeded();
                await StartTest();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not RegistrationException and not FirmwareNotVerifiedException)
            {
                Status = "Error";
                Log += "ERROR: " + ex.Message + "\n";

                _cycleState = CycleState.WaitingRemove;

                await WaitBoardRemovedAfterError();
            }
        }

        /// <summary>
        /// Логує помилку ST-LINK лише коли вона змінилась, щоб не дублювати шум.
        /// </summary>
        private void LogConnectionErrorIfChanged()
        {
            string error = _firmwareService.LastConnectionError;

            if (string.IsNullOrWhiteSpace(error) ||
                error == _lastConnectionError)
                return;

            _lastConnectionError = error;
            Log += "ST-LINK/API: " + error + "\n";
        }

        private async Task FlashOnlyTestFirmware()
        {
            await _testFirmwareWorkflow.FlashOnlyTestFirmware();
        }

        /// <summary>
        /// Готує rework-цикл: визначає MCU, прошиває тестову прошивку і запускає тест.
        /// </summary>
        private async Task PrepareReflashWithTestFirmware()
        {
            try
            {
                _cycleState = CycleState.Flashing;

                Status = "Preparing reflash";
                ProgressValue = 30;
                Log += "=== ПЕРЕПРОШИВКА: СПОЧАТКУ ТЕСТОВА ===\n";

                (string deviceType, string result) = await FlashAutoTestFirmwareWithUnlockSessionAndRetry();
                _currentDeviceType = deviceType;

                if (TestFirmwareFailed(result))
                {
                    Status = "Test firmware error";
                    ProgressValue = 100;
                    Log += result + "\n";
                    Log += "\n=== ТЕСТОВУ ПРОШИВКУ НЕ ЗАЛИТО ===\n";
                    Log += ">>> Заберіть плату зі стенда...\n";
                    MainViewModelHelpers.ShowTestErrorDialog("Помилка тестової прошивки", result);

                    _cycleState = CycleState.WaitingRemove;

                    await WaitBoardRemovedAfterError();
                    return;
                }

                Log += result + "\n";
                Log += "\n=== ТЕСТОВУ ПРОШИВКУ ЗАЛИТО ===\n";

                if (_skipReflashDiagnosticsReport)
                {
                    Log += "=== REPORT ПРОПУЩЕНО ===\n";
                    await StartReflashFlashing();
                    return;
                }

                await StartTest();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not RegistrationException and not FirmwareNotVerifiedException)
            {
                Status = "Error";
                Log += "ERROR: " + ex.Message + "\n";

                _cycleState = CycleState.WaitingRemove;

                await WaitBoardRemovedAfterError();
            }
        }

        private async Task<(string DeviceType, string Output)> FlashAutoTestFirmwareWithUnlockSessionAndRetry()
        {
            (string deviceType, string output) =
                await _testFirmwareService.FlashAutoTestFirmwareWithUnlockSession();

            if (!TestFirmwareFailed(output))
                return (deviceType, output);

            Log += "\nWARNING: MCU/RDP не готові. Робимо power cycle і пробуємо ще раз...\n";

            await _stand.PowerCycleToStlinkMode();

            return await _testFirmwareService.FlashAutoTestFirmwareWithUnlockSession();
        }

        private async Task<string> FlashAutoTestFirmwareWithRetry(string deviceType)
        {
            string result = await _testFirmwareService.FlashTestFirmwareForDevice(deviceType);

            if (!TestFirmwareFailed(result))
                return result;

            Log += "\nWARNING: MCU не визначився після RDP unlock. Робимо power cycle і пробуємо ще раз...\n";

            if (_workMode == WorkMode.Production)
                await _stand.PowerOnToStlinkMode();
            else
                await _stand.PowerCycleToStlinkMode();

            return await _testFirmwareService.FlashTestFirmwareForDevice(deviceType);
        }

        /// <summary>
        /// Зчитує тип MCU з повторною спробою після power-cycle у ST-LINK режимі.
        /// </summary>
        private async Task<string> GetDeviceTypeWithRetry(string context)
        {
            string deviceType = await _firmwareService.GetDeviceType();

            if (IsKnownDeviceType(deviceType))
                return deviceType;

            Log += $"WARNING: MCU не визначився ({context}): {deviceType}\n";
            Log += "=== Повторно подаємо живлення в ST-LINK режимі ===\n";

            await _stand.SendCommand("POWER_OFF", BoardInsertPowerOffDelayMs);
            await _stand.SendCommand("POWER_ON", StandController.PowerOnSettleDelayMs, enforceMinimumDelay: false);

            return await _firmwareService.GetDeviceType();
        }

        private static bool IsKnownDeviceType(string deviceType)
        {
            return deviceType is "G0" or "C0";
        }

        private static bool TestFirmwareFailed(string result)
        {
            return FirmwareResult.IsFailure(result) ||
                   result.Contains("UNKNOWN", StringComparison.OrdinalIgnoreCase);
        }

        private async Task<string> FlashProductionFirmwareWithRecovery(string firmwareToFlash)
        {
            string result = await _firmwareService.FlashProductionFirmware(firmwareToFlash);

            if (!IsRecoverableStlinkFlashFailure(result))
                return result;

            Log += "WARNING: ST-LINK/API lost during flash. Повторно подаємо живлення і пробуємо ще раз...\n";
            await _stand.PowerCycleToStlinkMode();

            return await _firmwareService.FlashProductionFirmware(firmwareToFlash);
        }

        private async Task<FirmwareService.ProductionFlashSessionResult> FlashProductionFirmwareSessionWithRecovery(
            string firmwareToFlash)
        {
            FirmwareService.ProductionFlashSessionResult result = await _firmwareService
                .FlashProductionFirmwareSession(
                    firmwareToFlash,
                    deviceType => ValidateProductionFlashSessionDevice(deviceType, firmwareToFlash));

            if (!IsRecoverableStlinkFlashFailure(result.Output))
                return result;

            Log += "WARNING: ST-LINK/API lost during flash. Повторно подаємо живлення і пробуємо ще раз...\n";
            await _stand.PowerCycleToStlinkMode();

            return await _firmwareService.FlashProductionFirmwareSession(
                firmwareToFlash,
                deviceType => ValidateProductionFlashSessionDevice(deviceType, firmwareToFlash));
        }

        /// <summary>
        /// Перевіряє відповідність виробничої прошивки типу MCU перед записом.
        /// </summary>
        private static string ValidateProductionFlashSessionDevice(string deviceType, string firmwarePath)
            => FirmwareCompatibility.Validate(deviceType, firmwarePath);
        private static bool IsRecoverableStlinkFlashFailure(string result)
        {
            return result.Contains("STM32CubeProgrammer API unavailable", StringComparison.OrdinalIgnoreCase) ||
                   result.Contains("getStLinkList", StringComparison.OrdinalIgnoreCase) ||
                   result.Contains("connect attempts", StringComparison.OrdinalIgnoreCase) ||
                   result.Contains("ST-LINK", StringComparison.OrdinalIgnoreCase) ||
                   result.Contains("timeout", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Обробляє UART-дані тесту, визначає результат діагностики і переводить цикл далі.
        /// </summary>
        /// <summary>
        /// Removes the previous board's lines from the log, keeping what this cycle has logged
        /// so far (e.g. "Тест запущено"). Called once per board, when the next board shows up.
        /// </summary>
        private void ClearPreviousBoardLog()
        {
            if (!_clearLogOnNextBoard)
                return;

            _clearLogOnNextBoard = false;
            int start = Math.Min(_cycleLogStart, Log.Length);
            Log = Log.Substring(start);
        }

        private void OnDataReceived(string data)
        {
            // Queued data must not complete a later board's test.
            var completion = _diagnosticsCompletion;
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    // First UART data of a board under test = the next board is here
                    // (production and test-only start with the test, without board detection).
                    if (_cycleState == CycleState.Testing)
                        ClearPreviousBoardLog();
                    Log += data + "\n";
                    if (_cycleState != CycleState.Testing || completion == null ||
                        completion != _diagnosticsCompletion || completion.Task.IsCompleted)
                        return;

                    foreach (string line in data.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    {
                        bool? passed = _diagnosticsParser.ProcessLine(line.Trim());
                        if (passed.HasValue)
                        {
                            completion.TrySetResult(passed.Value);
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    completion?.TrySetException(ex);
                    Log += "UART ERROR: " + ex.Message + "\n";
                }
            });
        }

        private async Task HandleDiagnosticsResult(bool passed)
        {
            RunToken.ThrowIfCancellationRequested();
            if (!string.Equals(
                    _diagnosticsParser.LastMcuSerial,
                    "TEST",
                    StringComparison.OrdinalIgnoreCase))
            {
                _localDatabaseService.SaveDiagnosticReport(
                    _currentDeviceType,
                    _diagnosticsParser.LastReport,
                    passed);
            }
            if (passed)
            {
                Status = "Test OK";
                ProgressValue = 70;
                Log += "=== ТЕСТ ПРОЙДЕНО ===\n";
                if (_testOnlyMode)
                {
                    await CompleteSuccessfulTestOnly();
                    return;
                }

                if (!_singleProductionFlash)
                    await WaitForSerialAsync();
                await StopSuccessfulTestAndFlash();
                return;
            }

            Status = "Test Error";
            ProgressValue = 100;
            Log += "=== ТЕСТ НЕ ПРОЙДЕНО ===\n";
            Log += $"SIG: {_diagnosticsParser.LastSig}\n";
            Log += ">>> Заберіть плату зі стенда...\n";
            MainViewModelHelpers.ShowTestErrorDialog("Помилка тесту",
                _diagnosticsParser.LastReport);
            RunToken.ThrowIfCancellationRequested();
            if (_testOnlyMode)
            {
                await WaitRemoveForNextTest();
                return;
            }
            await StopTestAndWaitRemove();
        }

        private async Task WaitForSerialAsync()
        {
            _serialCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                if (_workMode == WorkMode.Production && CaptureProductionSerialAfterSuccessfulTest())
                    return;

                _cycleState = CycleState.WaitingSerial;
                IsSerialInputEnabled = true;
                if (_workMode == WorkMode.Reflash)
                    Log += _boardType == BoardType.Fcat2
                        ? ">>> Введіть серійний номер V + 7 цифр для початку прошивки...\n"
                        : ">>> Введіть серійний номер D + 6 або 7 цифр для початку прошивки...\n";
                if (IsSerialReadyForCurrentMode(ScannedSerial))
                    ScheduleNextStepAfterSerialEntered();

                _currentBoardSerial = await _serialCompletion.Task.WaitAsync(RunToken);
                if (_workMode == WorkMode.Production)
                {
                    ScannedSerial = "";
                    IsSerialInputEnabled = true;
                }
            }
            finally
            {
                _serialCompletion = null;
            }
        }

        /// <summary>
        /// Після успішного тесту фіксує виробничий серійник або переводить цикл в очікування серійника.
        /// </summary>
        private bool CaptureProductionSerialAfterSuccessfulTest()
        {
            if (_retryingProductionBoard &&
                !string.IsNullOrWhiteSpace(_currentBoardSerial))
            {
                Log += $">>> Повторна спроба для серійника {_currentBoardSerial}\n";
                return true;
            }

            if (IsSerialReadyForCurrentMode(ScannedSerial))
            {
                _currentBoardSerial = ScannedSerial.Trim();
                ScannedSerial = "";
                return true;
            }

            _cycleState = CycleState.WaitingSerial;
            Status = "Waiting serial";
            ProgressValue = 75;
            IsSerialInputEnabled = true;
            SerialInputFocusRequested?.Invoke(true);
            Log += _boardType == BoardType.Fcat2
                ? ">>> Тест пройдено. Введіть серійний номер V + 7 цифр для початку прошивки...\n"
                : ">>> Тест пройдено. Введіть серійний номер D + 7 цифр для початку прошивки...\n";
            return false;
        }

        /// <summary>
        /// Планує запуск наступного кроку після введення валідного серійного номера.
        /// </summary>
        private void ScheduleNextStepAfterSerialEntered()
        {
            _serialEntryCts?.Cancel();
            _serialEntryCts?.Dispose();
            _serialEntryCts = new CancellationTokenSource();

            _ = StartNextStepAfterSerialEntered(_serialEntryCts.Token);
        }

        /// <summary>
        /// Запускає прошивку або тест після серійника, захищаючись від повторного старту.
        /// </summary>
        private async Task StartNextStepAfterSerialEntered(CancellationToken cancellationToken)
        {
            try
            {
                // A reflash serial may contain either 6 or 7 digits after D.
                // Wait until the scanner finishes sending characters before accepting
                // the shorter valid form.
                await Task.Delay(SerialEntryDebounceDelayMs, cancellationToken);

                if (_cycleState != CycleState.WaitingSerial)
                    return;

                cancellationToken.ThrowIfCancellationRequested();

                if (_startingFlashAfterSerial)
                    return;

                if (!IsSerialReadyForCurrentMode(ScannedSerial))
                {
                    SerialInputFocusRequested?.Invoke(true);
                    return;
                }

                _startingFlashAfterSerial = true;
                IsSerialInputEnabled = false;
                _serialCompletion?.TrySetResult(ScannedSerial.Trim());
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _serialCompletion?.TrySetException(ex);
            }
            finally
            {
                _startingFlashAfterSerial = false;
            }
        }

        /// <summary>
        /// Перевіряє серійний номер за правилами активного режиму роботи.
        /// </summary>
        private bool IsSerialReadyForCurrentMode(string serial)
        {
            return _workMode == WorkMode.Production
                ? IsProductionSerialValid(serial)
                : IsReflashSerialValid(serial);
        }

        private bool IsReflashSerialValid(string serial)
        {
            string trimmedSerial = serial.Trim();

            // FCAT2 boards only have V serials: a D serial is a wrong board or a wrong board type.
            if (_boardType == BoardType.Fcat2)
                return IsFcat2Serial(trimmedSerial);

            if ((trimmedSerial.Length != 7 && trimmedSerial.Length != 8) ||
                char.ToUpperInvariant(trimmedSerial[0]) != 'D')
                return false;

            for (int index = 1; index < trimmedSerial.Length; index++)
            {
                if (!char.IsDigit(trimmedSerial[index]))
                    return false;
            }

            return true;
        }

        private bool IsProductionSerialValid(string serial)
        {
            string trimmedSerial = serial.Trim();

            if (_boardType == BoardType.Fcat2 && IsFcat2Serial(trimmedSerial))
                return true;

            if (trimmedSerial.Length != 8 || trimmedSerial[0] != 'D')
                return false;

            for (int index = 1; index < trimmedSerial.Length; index++)
            {
                if (!char.IsDigit(trimmedSerial[index]))
                    return false;
            }

            return true;
        }

        private static bool IsFcat2Serial(string serial)
        {
            string compact = new string(serial.Where(char.IsLetterOrDigit).ToArray());
            return compact.Length == 8 && char.ToUpperInvariant(compact[0]) == 'V' &&
                   compact[1..].All(char.IsDigit);
        }

        private async Task CycleBoardPowerWhileWaiting()
        {
            if (_workMode == WorkMode.Reflash)
            {
                await PrepareReflashBoardDetectionAttempt();
                return;
            }

            await _stand.SendCommand("POWER_OFF", BoardInsertPowerOffDelayMs);

            if (_cycleState != CycleState.WaitingBoard)
                return;

            await _stand.SendCommand("POWER_ON", BoardInsertPowerOnDelayMs, enforceMinimumDelay: false);
        }

        private async Task PrepareReflashBoardDetectionAttempt()
        {
            await _stand.SendCommand(
                "POWER_OFF",
                ReflashBoardDetectionPowerOffDelayMs,
                enforceMinimumDelay: false);

            if (_cycleState != CycleState.WaitingBoard)
                return;

            await _stand.SetStlinkMode(
                ReflashBoardDetectionStlinkDelayMs,
                enforceMinimumDelay: false);
            await _stand.SendCommand("POWER_ON", 0, enforceMinimumDelay: false);
        }

        /// <summary>
        /// Перевіряє ST-LINK і робить одну спробу відновлення живленням.
        /// </summary>
        private async Task<bool> EnsureStlinkReady(string context)
        {
            if (await _firmwareService.CheckConnection())
                return true;

            Log += $"WARNING: ST-LINK немає зв'язку ({context}). Повторно подаємо живлення...\n";

            await _stand.PowerCycleToStlinkMode();

            if (await _firmwareService.CheckConnection())
            {
                Log += "=== ST-LINK зв'язок відновлено ===\n";
                return true;
            }

            Status = "No ST-LINK";
            Log += "ERROR: ST-LINK не бачить плату після повторного подання живлення\n";
            Log += ">>> Заберіть плату зі стенда...\n";

            return false;
        }

        /// <summary>
        /// Запускає UART-тест у режимі, який відповідає поточному сценарію.
        /// </summary>
        private async Task StartTest()
        {
            _cycleState = CycleState.Testing;
            // Невалідний або недописаний номер оператор може виправити під час тесту.
            IsSerialInputEnabled = !IsSerialReadyForCurrentMode(ScannedSerial);

            _diagnosticsParser.Reset();
            _diagnosticsCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);

            if (_workMode == WorkMode.Production)
            {
                await _stand.SetUartModeKeepingPowerOn();
            }
            else if (_workMode == WorkMode.Reflash)
            {
                await _stand.SendCommand("POWER_OFF", 0, enforceMinimumDelay: false);
                await _stand.SetUartMode(
                    ReflashUartModeSwitchDelayMs,
                    enforceMinimumDelay: false);
                await _stand.SendCommand("POWER_ON", 0, enforceMinimumDelay: false);
            }
            else
            {
                await _stand.SetUartModeAndEnsurePowerOn();
            }

            Status = "Testing";
            ProgressValue = 60;
            Log += "Тест запущено\n";
            bool passed = await _diagnosticsCompletion.Task.WaitAsync(RunToken);
            _diagnosticsCompletion = null;
            await HandleDiagnosticsResult(passed);
        }

        private async Task StopTestAndWaitRemove()
        {
            _cycleState = CycleState.WaitingRemove;

            await _stand.SendCommand("POWER_OFF", StandController.UartPowerOffDelayMs);
            await _stand.SetStlinkMode();
            await Task.Delay(100, RunToken);

            await WaitBoardRemovedAfterError();
        }

        /// <summary>
        /// Зупиняє успішний тест і передає плату в сценарій прошивки активного режиму.
        /// </summary>
        private async Task StopSuccessfulTestAndFlash()
        {
            if (_workMode == WorkMode.Production)
            {
                await StopProductionTestAndFlash();
                return;
            }

            if (_workMode == WorkMode.Reflash)
            {
                await StopReflashTestAndFlash();
                return;
            }

            Log += "ERROR: Wrong mode after successful test\n";
            RequestStop();
        }

        /// <summary>
        /// Після тесту готує стенд до виробничої прошивки через ST-LINK.
        /// </summary>
        private async Task StopProductionTestAndFlash()
        {
            _cycleState = CycleState.Flashing;
            await _productionFlashWorkflow.FlashAfterSuccessfulTest();
        }

        private async Task StopReflashTestAndFlash()
        {
            _cycleState = CycleState.Flashing;
            await _reflashWorkflow.FlashAfterSuccessfulTest();
        }

        /// <summary>
        /// Завершує режим чистого тестування без прошивки і реєстрації плати.
        /// </summary>
        private async Task CompleteSuccessfulTestOnly()
        {
            await _stand.SendCommand("BUZZ_OK", BuzzerOkDelayMs);

            Status = "Test OK";
            ProgressValue = 100;
            Log += "Тестування завершено\n";
            Log += ">>> Заберіть плату зі стенда...\n";
            await WaitRemoveForNextTest();
        }

        /// <summary>
        /// Test-only loop: switches the fixture back to ST-LINK, waits until the board is removed
        /// and restarts the cycle, which then waits for the next board. Runs until "Стоп".
        /// </summary>
        private async Task WaitRemoveForNextTest()
        {
            _cycleState = CycleState.WaitingRemove;

            await _stand.SendCommand("POWER_OFF", StandController.UartPowerOffDelayMs);
            await _stand.SetStlinkMode();
            await Task.Delay(100, RunToken);

            await WaitBoardRemoved();
        }

        /// <summary>
        /// Виконує виробничу прошивку з перевіркою MCU та recovery-спробою.
        /// </summary>
        private async Task StartProductionFlashing()
        {
            try
            {
                Status = "Preparing flash";
                ProgressValue = 80;

                Status = "Flashing";
                ProgressValue = 90;
                Log += "Прошивка...\n";

                await EnsureFirmwareVerified(ProductionFirmwarePath);

                string boardValidation = FirmwareCompatibility.ValidateBoard(_boardType.DisplayName(), ProductionFirmwarePath);
                if (!string.IsNullOrEmpty(boardValidation))
                {
                    await HandleFirmwareValidationFailure(boardValidation);
                    return;
                }

                FirmwareService.ProductionFlashSessionResult result =
                    await FlashProductionFirmwareSessionWithRecovery(ProductionFirmwarePath);

                _currentDeviceType = result.DeviceType;

                if (FirmwareResult.IsFailure(result.Output))
                {
                    if (IsKnownDeviceType(result.DeviceType) &&
                        FirmwareCompatibility.ValidateBoard(_boardType.DisplayName(), ProductionFirmwarePath).Length > 0)
                    {
                        await HandleFirmwareValidationFailure(FirmwareCompatibility.ValidateBoard(_boardType.DisplayName(), ProductionFirmwarePath));
                        return;
                    }
                    if (IsKnownDeviceType(result.DeviceType) &&
                        FirmwareCompatibility.Validate(result.DeviceType, ProductionFirmwarePath).Length > 0)
                    {
                        await HandleFirmwareValidationFailure(result.Output);
                        return;
                    }
                    Log += result.Output + "\n";
                    Status = "Flash Error";
                    ProgressValue = 100;
                    Log += "=== ПОМИЛКА ПРОШИВКИ ===\n";

                    Log += ">>> Заберіть плату зі стенда...\n";

                    _cycleState = CycleState.WaitingRemove;

                    await WaitBoardRemovedAfterError();
                    return;
                }

                Log += result.Output + "\n";

                await CompleteSuccessfulFlash(ProductionFirmwarePath);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not RegistrationException and not FirmwareNotVerifiedException)
            {
                Status = "Flash Error";
                ProgressValue = 100;
                Log += "ERROR: " + ex.Message + "\n";

                _cycleState = CycleState.WaitingRemove;

                await WaitBoardRemovedAfterError();
            }
        }

        /// <summary>
        /// Виконує rework-прошивку відповідним файлом для визначеного MCU.
        /// </summary>
        private async Task StartReflashFlashing()
        {
            string firmwareToFlash;

            if (_currentDeviceType == "G0")
                firmwareToFlash = G0FirmwarePath;
            else if (_currentDeviceType == "C0")
                firmwareToFlash = C0FirmwarePath;
            else
            {
                Log += "ERROR: Unknown MCU for reflash\n";
                RequestStop();
                return;
            }

            await StartFlashing(firmwareToFlash);
        }

        private async Task StartFlashing(string firmwareToFlash)
        {
            try
            {
                Status = "Preparing flash";
                ProgressValue = 80;

                Status = "Flashing";
                ProgressValue = 90;
                Log += "Прошивка...\n";
                ClearSerialInputAfterFlashStart();

                await EnsureFirmwareVerified(firmwareToFlash);

                string validationError = FirmwareCompatibility.Validate(_currentDeviceType, firmwareToFlash);
                if (string.IsNullOrEmpty(validationError))
                    validationError = FirmwareCompatibility.ValidateBoard(_boardType.DisplayName(), firmwareToFlash);
                if (!string.IsNullOrEmpty(validationError))
                {
                    await HandleFirmwareValidationFailure(validationError);
                    return;
                }
                string result = await FlashProductionFirmwareWithRecovery(firmwareToFlash);

                if (FirmwareResult.IsFailure(result))
                {
                    Log += result + "\n";
                    Status = "Flash Error";
                    ProgressValue = 100;
                    Log += "=== ПОМИЛКА ПРОШИВКИ ===\n";
                    Log += ">>> Заберіть плату зі стенда...\n";

                    _cycleState = CycleState.WaitingRemove;

                    await WaitBoardRemovedAfterError();
                    return;
                }

                await CompleteSuccessfulFlash(firmwareToFlash);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not RegistrationException and not FirmwareNotVerifiedException)
            {
                Status = "Flash Error";
                ProgressValue = 100;
                Log += "ERROR: " + ex.Message + "\n";

                _cycleState = CycleState.WaitingRemove;

                await WaitBoardRemovedAfterError();
            }
        }

        /// <summary>
        /// Показує помилку відповідності та продовжує цикл після підтвердження оператора.
        /// </summary>
        private async Task HandleFirmwareValidationFailure(string details)
        {
            Status = "Wrong firmware";
            ProgressValue = 100;
            _cycleState = CycleState.WaitingRemove;
            Log += details + "\n";
            _showFirmwareErrorDialog(
                "Помилка відповідності прошивки",
                details.Trim() + "\n\nПрошивку не записано. Натисніть ОК, щоб продовжити цикл.");
            RunToken.ThrowIfCancellationRequested();
            await WaitBoardRemovedAfterError();
        }

        /// <summary>
        /// Фіксує успішну прошивку, реєструє плату або коробку і запускає наступний крок циклу.
        /// </summary>
        private async Task CompleteSuccessfulFlash(string firmwareToFlash)
        {
            if (_skipFlashRegistration)
                Log += "=== ТЕСТОВА ПЕРЕПРОШИВКА: дані не збережено ===\n";
            else
                await RegisterDeviceInDatabase(firmwareToFlash);

            if (!_skipFlashRegistration && _pendingReplacement == null)
                RegisterUniqueFlashedBoard();

            Status = "Flash OK";
            ProgressValue = 100;
            await _stand.SendCommand("BUZZ_OK", BuzzerOkDelayMs);

            _retryingProductionBoard = false;

            Log += "Прошивку завершено\n";

            Log += ">>> Заберіть плату зі стенда...\n";

            if (_pendingReplacement != null)
            {
                // One board only: the cycle ends here (no restart).
                await _stand.SendCommand("POWER_OFF", PowerOffBeforeRestartDelayMs);
                LogCurrentBoardCycleTime();
                Status = "Board replaced";
                Log += "=== ЗАМІНУ ПЛАТИ ЗАВЕРШЕНО: ЦИКЛ ЗУПИНЕНО ===\n";
                return;
            }

            if (_pendingBoxAddition != null && _boxAdditionSaved)
            {
                // One board only: the cycle ends here (no restart).
                Status = "Power off";
                await _stand.SendCommand("POWER_OFF", PowerOffBeforeRestartDelayMs);
                LogCurrentBoardCycleTime();
                Status = "Box updated";
                MessageBox.Show(
                    $"Плату {_pendingBoxAddition.Serial} прошито і додано в коробку № {_pendingBoxAddition.BoxNumber}.",
                    "Додати плату в коробку", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (_workMode == WorkMode.Production)
            {
                await PowerOffAndRestartProductionCycle();
                return;
            }

            _cycleState = CycleState.WaitingRemove;

            await WaitBoardRemoved();
        }
        private void ClearSerialInputAfterFlashStart()
        {
            if (_workMode != WorkMode.Reflash)
                return;

            if (string.IsNullOrEmpty(ScannedSerial))
                return;

            ScannedSerial = "";
        }

        /// <summary>
        /// У виробничому режимі вимикає живлення і відразу запускає наступний цикл.
        /// </summary>
        private async Task PowerOffAndRestartProductionCycle()
        {
            Status = "Power off";

            await _stand.SendCommand("POWER_OFF", PowerOffBeforeRestartDelayMs);

            if (_completedBox != null)
            {
                await ShowBoxCompletedWindow(_completedBox);
                _completedBox = null;

                if (_cycleState == CycleState.Idle)
                    return;
            }

            LogCurrentBoardCycleTime();

            await PowerOffAndRestartCycle();
        }

        /// <summary>
        /// Після помилки у виробничому або rework-режимі відразу запускає наступний цикл.
        /// У режимі тестової прошивки дає оператору паузу і очікує зняття плати.
        /// </summary>
        private async Task WaitBoardRemovedAfterError()
        {
            if (_workMode == WorkMode.Production)
            {
                _retryingProductionBoard = !string.IsNullOrWhiteSpace(_currentBoardSerial);
                Log += _pendingReplacement != null
                    ? $"=== ЗАМІНА ПЛАТИ {_pendingReplacement.OldSerial}: ОЧІКУВАННЯ ПОВТОРНОГО ТЕСТУ ===\n"
                    : "=== Після підтвердження помилки запускаємо наступний цикл ===\n";
                await PowerOffAndRestartProductionCycle();
                return;
            }

            if (_workMode == WorkMode.Reflash)
            {
                Log += "=== Помилку підтверджено. Запускаємо наступний цикл без очікування зняття плати ===\n";
                Status = "Power off";
                await _stand.SendCommand("POWER_OFF", PowerOffBeforeRestartDelayMs);
                LogCurrentBoardCycleTime();
                await PowerOffAndRestartCycle();
                return;
            }

            await Task.Delay(CycleErrorDelayMs, RunToken);
            await WaitBoardRemoved();
        }

        /// <summary>
        /// Очікує зняття плати зі стенда перед наступним циклом.
        /// </summary>
        private async Task WaitBoardRemoved()
        {
            if (_cycleState != CycleState.WaitingRemove)
                return;

            Status = "Power off";

            await _stand.SendCommand("POWER_OFF", PowerOffBeforeRestartDelayMs);

            if (_completedBox != null)
            {
                await ShowBoxCompletedWindow(_completedBox);
                _completedBox = null;
            }

            await WaitUntilBoardRemoved();

            LogCurrentBoardCycleTime();

            if (_measureBoardCycleTime)
                StopRunTimer();

            await PowerOffAndRestartCycle();
        }

        private void LogCurrentBoardCycleTime()
        {
            TimeSpan? elapsed = _cycleTimer.FinishBoardCycle();
            if (elapsed == null)
                return;

            Log += $"Час циклу плати: {elapsed:hh\\:mm\\:ss}\n";
        }

        private async Task WaitUntilBoardRemoved()
        {
            Status = "Remove board";
            int consecutiveAbsentChecks = 0;

            while (_cycleState == CycleState.WaitingRemove)
            {
                await _stand.SendCommand("POWER_ON", BoardInsertPowerOnDelayMs, enforceMinimumDelay: false);

                // Після успішної перепрошивки STM32CubeProgrammer ще може завершувати
                // попередню native-сесію, а MCU — виконувати RESET. Не підключаємося до
                // ST-LINK одразу, інакше ConnectStLink інколи падає в native API.
                if (_workMode == WorkMode.Reflash)
                    await Task.Delay(ReflashBoardPresenceSettleDelayMs, RunToken);

                bool boardPresent = await _firmwareService.CheckBoardPresence();

                await _stand.SendCommand("POWER_OFF", BoardInsertPowerOffDelayMs);

                // Confirm removal so a transient ST-LINK failure cannot restart flashing.
                consecutiveAbsentChecks = boardPresent ? 0 : consecutiveAbsentChecks + 1;
                if (consecutiveAbsentChecks >= 2)
                    return;
            }
        }

        /// <summary>
        /// Вимикає живлення, скидає серійник і стартує наступну ітерацію циклу.
        /// </summary>
        private Task PowerOffAndRestartCycle()
        {
            RunToken.ThrowIfCancellationRequested();
            _restartCycle = true;
            return Task.CompletedTask;
        }

        private void RequestStop()
        {
            _runCts?.Cancel();
            _serialEntryCts?.Cancel();
            _cycleState = CycleState.Idle;
        }

        public Task StopAll()
        {
            if (_loadingData)
            {
                _startCancelled = true;
                return Task.CompletedTask;
            }
            if (!_stopTask.IsCompleted)
                return _stopTask;
            _stopTask = StopCoreAsync();
            return _stopTask;
        }

        private async Task StopCoreAsync()
        {
            RequestStop();
            if (!_runTask.IsCompleted)
            {
                Status = "Stopping";
                await _runTask;
                return;
            }

            try
            {
                IsBusy = true;
                if (_serial.IsOpen)
                    await _stand.StopAsync();
                Status = "Stopped";
            }
            catch (Exception ex)
            {
                Log += "STOP ERROR: " + ex.Message + "\n";
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task ShutdownAsync()
        {
            _isClosed = true;
            await StopAll();
            _serial.DataReceived -= OnDataReceived;
            _serial.Close();
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected void OnPropertyChanged([CallerMemberName] string? name = null)
        {
            PropertyChanged?.Invoke(
                this,
                new PropertyChangedEventArgs(name)
            );
        }
        /// <summary>
        /// Завершує поточну коробку за підтвердженням оператора.
        /// </summary>

        private void CompleteCurrentProductionBoxByOperator()
        {
            MessageBoxResult result = MessageBox.Show(
                "Завершити поточну коробку і почати нову?",
                "Нова коробка",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes)
                return;

            CompleteCurrentProductionBox(showDialog: true);
        }

        private bool CompleteCurrentProductionBox(bool showDialog)
        {
            BoxReport? report = _boxTracking.HasCurrentBox
                ? _boxTracking.GetCurrentBoxReport(BoxQuantity, FirmwareName)
                : null;

            if (report == null)
                return true;

            var nextBox = _boxTracking.GetState(BoxQuantity, FirmwareName);
            nextBox.BoxNumber++;
            nextBox.SerialNumbers.Clear();
            try
            {
                _localDatabaseService.CompleteProductionBox(_currentUser.Id, report, nextBox);
            }
            catch (Exception ex)
            {
                Log += "LOCAL DB ERROR: " + ex.Message + "\n";
                MessageBox.Show("Не вдалося зберегти коробку. Спробуйте ще раз.", "Коробка",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
            _boxTracking.NextBox();
            if (!_currentUser.IsOffline)
                ScheduleBackgroundSync();
            ResetProductionBoxTimer();
            NotifyProductionBoxChanged();
            LoadLocalDataForCurrentTab();

            if (showDialog)
            {
                Log += $"=== Коробку №{report.BoxNumber} завершено вручну: {report.Quantity} шт. ===\n";
                MessageBox.Show(
                    $"Коробку №{report.BoxNumber} завершено: {report.Quantity} шт.",
                    "Нова коробка",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            return true;
        }

        private void NotifyProductionBoxChanged()
        {
            NewProductionBoxCommand.RaiseCanExecuteChanged();
        }

        /// <summary>
        /// Завантажує стартову статистику та локальні дані з урахуванням доступності API.
        /// </summary>
        private async Task RefreshApiDataAsync()
        {
            var snapshot = await Task.Run(() => (
                Boxes: _apiService.LoadBoxReports(),
                Reworks: _apiService.LoadReworkSummaries(DateTime.Today),
                Tested: _apiService.CountDeviceRegistrationsFrom(DateTime.Today, TestRegistrationType),
                Flashed: _apiService.CountDeviceRegistrationsFrom(DateTime.Today, ProductionRegistrationType),
                Reflashed: _apiService.CountDeviceRegistrationsFrom(DateTime.Today, ReworkRegistrationType)));
            if (_isClosed)
                return;
            _boxTracking.LoadReports(snapshot.Boxes);
            _globalReworkSummaries = snapshot.Reworks;
            _testedToday = snapshot.Tested;
            _flashedToday = snapshot.Flashed;
            _reflashedToday = snapshot.Reflashed;
            OnPropertyChanged(nameof(FlashedToday));
        }

        private void LoadOfflineData(string message)
        {
            _globalReworkSummaries = null;
            try
            {
                _boxTracking.LoadReports(_localDatabaseService.LoadPendingBoxReports());
                LoadTodayCountersFromLocalDatabase();

                Log += message + "\n";
            }
            catch (Exception localEx)
            {
                _boxTracking.LoadReports(Array.Empty<BoxReport>());
                ResetTodayCounters();
                LocalDataRows.Clear();

                Log += "LOCAL DB ERROR: " + localEx.Message + "\n";
                Log += "=== TEST MODE: стартуємо без завантаження статистики ===\n";
            }

            LoadLocalDataForCurrentTab();
            OnPropertyChanged(nameof(FlashedToday));
        }

        private void LoadTodayCountersFromLocalDatabase()
        {
            _testedToday = _localDatabaseService.CountPendingDeviceRegistrationsFrom(DateTime.Now, TestRegistrationType);
            _flashedToday = _localDatabaseService.CountPendingDeviceRegistrationsFrom(DateTime.Now, ProductionRegistrationType);
            _reflashedToday = _localDatabaseService.CountPendingReworksFrom(DateTime.Now);
        }

        private void ResetTodayCounters()
        {
            _testedToday = 0;
            _flashedToday = 0;
            _reflashedToday = 0;
        }

        /// <summary>
        /// Оновлює таблицю локальних даних для активної вкладки.
        /// </summary>
        private void LoadLocalDataForCurrentTab()
        {
            LocalDataRows.Clear();

            try
            {
                LocalDataTableSnapshot table = _footerMode switch
                {
                    WorkMode.TestFirmware => _localDataTables.BuildTestFirmware(),
                    WorkMode.Reflash => _localDataTables.BuildReflash(
                        DateTime.Today,
                        _globalReworkSummaries),
                    _ => _localDataTables.BuildProduction(
                        DateTime.Today,
                        _productionBoxActive,
                        BoxQuantity,
                        FirmwareName)
                };

                ApplyLocalDataTable(table);
            }
            catch (Exception ex)
            {
                Log += "LOCAL DB ERROR: " + ex.Message + "\n";
            }
        }

        private void ApplyLocalDataTable(LocalDataTableSnapshot table)
        {
            LocalDataHeader1 = table.Header1;
            LocalDataHeader2 = table.Header2;
            LocalDataHeader3 = table.Header3;
            LocalDataHeader4 = table.Header4;
            LocalDataHeader5 = table.Header5;
            LocalDataEmptyText = table.EmptyText;

            foreach (LocalDataRow row in table.Rows)
                LocalDataRows.Add(row);
        }

        private void DeleteLocalDataRow(LocalDataRow? row)
        {
            if (row == null || !row.CanDelete)
                return;

            MessageBoxResult result = MessageBox.Show(
                $"Видалити локальні переробки замовлення {row.KeyOrderId}?",
                "Видалення переробки",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes)
                return;

            try
            {
                _localDatabaseService.DeletePendingReworks(row.KeyOrderId, row.KeyFirmwareName);
                LoadTodayCountersFromLocalDatabase();
                LoadLocalDataForCurrentTab();
                OnPropertyChanged(nameof(FlashedToday));

                Log += $"=== LOCAL DB: переробки замовлення {row.KeyOrderId} видалено ===\n";
            }
            catch (Exception ex)
            {
                Log += "LOCAL DB ERROR: " + ex.Message + "\n";
            }
        }

        /// <summary>
        /// Path to the firmware of the production flash: the box's firmware for "Додати плату в коробку".
        /// </summary>
        private string ProductionFirmwarePath => _pendingBoxAddition?.FirmwarePath ?? FirmwarePath;

        private async Task AddBoardToBoxFromRow(LocalDataRow? row)
        {
            if (row == null || row.KeyBoxReportId <= 0 || IsBusy)
                return;

            BoxReport? report = _localDatabaseService.LoadPendingBoxReports()
                .FirstOrDefault(item => item.LocalId == row.KeyBoxReportId);
            await StartBoxAddition(report?.BoxNumber);
        }

        /// <summary>
        /// "Додати плату в коробку": коробку закрили без однієї плати. Плата на стенді проходить
        /// тест і прошивку прошивкою коробки, після чого записується в цю коробку
        /// (кількість + 1, новий діапазон) локально і на сервері (BOX_ADD).
        /// </summary>
        private async Task StartBoxAddition(int? boxNumber)
        {
            if (IsBusy || !SelectBoardType())
                return;

            string serialFormat = _boardType == BoardType.Fcat2 ? "V + 7 цифр" : "D + 7 цифр";
            var window = new global::FCatFlasher.BoxAdditionWindow(
                _localDatabaseService, FirmwarePath,
                IsProductionSerialValid,
                serial => _boardType == BoardType.Fcat2 ? NormalizeFcat2Serial(serial) : serial.Trim(),
                serialFormat, boxNumber)
            {
                Owner = Application.Current.MainWindow
            };
            if (window.ShowDialog() != true || window.SelectedBox == null)
                return;

            if (!await VerifyFirmwareInLibrary("Додати плату в коробку", window.FirmwarePath))
                return;

            if (!EnsureConnected())
                return;

            BoxReport box = window.SelectedBox;
            _pendingBoxAddition = new PendingBoxAddition(box.LocalId, box.BoxNumber, box.FirmwareName,
                window.FirmwarePath, window.Serial);
            _boxAdditionSaved = false;
            _workMode = WorkMode.Production;
            _singleProductionFlash = true;
            _measureBoardCycleTime = true;
            _startRunTimerOnBoardDetected = true;
            _stlinkSelectedForRun = false;
            ResetRunTimer();
            Log += $"=== ДОДАВАННЯ ПЛАТИ {window.Serial} В КОРОБКУ № {box.BoxNumber}, " +
                   $"прошивка {System.IO.Path.GetFileName(window.FirmwarePath)} ===\n";

            try
            {
                await StartFullCycle();
            }
            finally
            {
                _pendingBoxAddition = null;
                _boxAdditionSaved = false;
                _singleProductionFlash = false;
                _measureBoardCycleTime = false;
            }
        }

        /// <summary>
        /// Записує прошиту плату в коробку: реєстрація BOX_ADD і новий склад коробки в одній транзакції.
        /// </summary>
        private void SaveBoxAddition(string firmwarePath)
        {
            PendingBoxAddition addition = _pendingBoxAddition!;
            BoxReport? box = _localDatabaseService.LoadPendingBoxReports()
                .FirstOrDefault(item => item.LocalId == addition.BoxLocalId);
            if (box == null)
                throw new RegistrationException($"Плату {addition.Serial} прошито, але не записано в коробку.",
                    new InvalidOperationException($"Коробку № {addition.BoxNumber} не знайдено в локальній базі."));

            BoxReport? other = _localDatabaseService.LoadPendingBoxReports()
                .FirstOrDefault(item => BoxReportEditor.Contains(item, addition.Serial));
            if (other != null)
                throw new RegistrationException($"Плату {addition.Serial} прошито, але не записано в коробку.",
                    new InvalidOperationException($"Плата вже є в коробці № {other.BoxNumber}."));

            if (!BoxReportEditor.TryAdd(box, addition.Serial, out BoxReport updated, out string error))
                throw new RegistrationException($"Плату {addition.Serial} прошито, але не записано в коробку.",
                    new InvalidOperationException(error));

            bool boxWasSynced;
            try
            {
                boxWasSynced = _localDatabaseService.AddBoardToCompletedBox(
                    _currentUser.Id, updated, BoxReportEditor.Expand(box.SerialNumbersText).FirstOrDefault() ?? "",
                    addition.Serial, GetCurrentMcuId(), GetCurrentMcuName(), addition.FirmwareName, firmwarePath);
            }
            catch (Exception ex)
            {
                throw new RegistrationException(
                    $"Плату {addition.Serial} прошито, але не записано в коробку № {addition.BoxNumber}. " +
                    "Цикл зупинено; перевірте локальну базу.", ex);
            }

            _boxAdditionSaved = true;
            IncrementTodayCounter(GetCurrentRegistrationType());
            _boxTracking.LoadReports(_localDatabaseService.LoadPendingBoxReports());
            LoadLocalDataForCurrentTab();
            Log += $"=== КОРОБКА № {addition.BoxNumber}: додано {addition.Serial}, " +
                   $"тепер {updated.Quantity} шт. ({updated.SerialNumbersText}) ===\n";
            Log += boxWasSynced
                ? "Коробку вже відправлено на сервер: сервер оновить її під час синхронізації.\n"
                : "Коробка ще не на сервері: вона піде на сервер уже з цією платою.\n";
            if (!_currentUser.IsOffline)
                ScheduleBackgroundSync();
        }

        private sealed record PendingBoxAddition(int BoxLocalId, int BoxNumber, string FirmwareName,
            string FirmwarePath, string Serial);

        /// <summary>
        /// "Заміна плати" (як у PCBTester): нова плата на стенді проходить UART-тест і виробничу
        /// прошивку, і лише після цього записується замість старої локально і на сервері (REPLACE).
        /// </summary>
        private async Task StartBoardReplacement()
        {
            if (!System.IO.File.Exists(FirmwarePath))
            {
                MessageBox.Show("Оберіть файл прошивки на вкладці «Прошивка».",
                    "Заміна плати", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var window = new global::FCatFlasher.BoardReplacementWindow(
                _localDatabaseService,
                IsProductionSerialValid,
                serial => _boardType == BoardType.Fcat2 ? NormalizeFcat2Serial(serial) : serial.Trim(),
                _boardType == BoardType.Fcat2 ? "V + 7 цифр" : "D + 7 цифр",
                System.IO.Path.GetFileName(FirmwarePath))
            {
                Owner = Application.Current.MainWindow
            };
            if (window.ShowDialog() != true)
                return;

            // The board may be in the current, not yet completed box (a defect found before the
            // box was closed), then in a completed local box, then in a box on the server.
            BoxReport? source = _boxTracking.GetCurrentBoxReport(BoxQuantity, FirmwareName);
            if (source != null && !BoxReportEditor.Contains(source, window.OldSerial))
                source = null;
            if (source == null)
            {
                List<BoxReport> localReports = _localDatabaseService.LoadPendingBoxReports().ToList();
                source = localReports.FirstOrDefault(report => BoxReportEditor.Contains(report, window.OldSerial));
            }
            if (source == null)
            {
                source = _apiService.LoadBoxReports()
                    .FirstOrDefault(report => BoxReportEditor.Contains(report, window.OldSerial));
            }

            if (source == null)
            {
                MessageBox.Show($"Плату {window.OldSerial} не знайдено ні в поточній, ні в завершених коробках.",
                    "Заміна плати", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!await VerifyFirmwareInLibrary("Заміна плати", FirmwarePath))
                return;

            if (!EnsureConnected())
                return;

            await RunBoardReplacement(window.OldSerial, window.NewSerial);
        }

        private async Task RunBoardReplacement(string oldSerial, string newSerial)
        {
            _pendingReplacement = new PendingReplacement(oldSerial, newSerial);
            _workMode = WorkMode.Production;
            _singleProductionFlash = true;
            _measureBoardCycleTime = true;
            _startRunTimerOnBoardDetected = true;
            _stlinkSelectedForRun = false;
            ResetRunTimer();
            Log += $"=== ЗАМІНА ПЛАТИ {oldSerial} -> {newSerial}, " +
                   $"прошивка {System.IO.Path.GetFileName(FirmwarePath)} ===\n";

            try
            {
                await StartFullCycle();
            }
            finally
            {
                _pendingReplacement = null;
                _singleProductionFlash = false;
                _measureBoardCycleTime = false;
            }
        }

        /// <summary>
        /// Записує успішну заміну в локальну базу і чергу на сервер; кількість прошитих плат не змінюється.
        /// </summary>
        private async Task SaveBoardReplacement(PendingReplacement replacement, string firmwarePath)
        {
            string userId = _currentUser.Id;
            string mcuId = GetCurrentMcuId();
            string mcuName = GetCurrentMcuName();
            string firmwareName = GetCurrentFirmwareName(firmwarePath);
            ReplacedBox? box;
            try
            {
                // Not on the UI thread: the database lock is held while a background sync is running.
                box = await Task.Run(() => _localDatabaseService.ReplaceBoard(userId,
                    replacement.OldSerial, replacement.NewSerial, mcuId, mcuName, firmwareName, firmwarePath));
            }
            catch (Exception ex)
            {
                throw new RegistrationException(
                    $"Плату {replacement.NewSerial} прошито, але заміну плати {replacement.OldSerial} не записано.", ex);
            }

            Log += $"=== ПЛАТУ {replacement.OldSerial} ЗАМІНЕНО; " +
                   $"НОВИЙ СЕРІЙНИК: {replacement.NewSerial}; MCU: {mcuId} ===\n";

            if (box == null)
            {
                if (!string.Equals(replacement.OldSerial, replacement.NewSerial, StringComparison.OrdinalIgnoreCase))
                    Log += $"Плати {replacement.OldSerial} немає в жодній коробці на цьому ПК: " +
                           "локально коробку не оновлено.\n";
            }
            else if (box.CurrentBoxUserId != null)
            {
                if (box.CurrentBoxUserId == userId &&
                    _localDatabaseService.LoadProductionBox(userId) is { } currentBox)
                    _boxTracking.Restore(currentBox);
                Log += $"Незавершену коробку № {box.BoxNumber} оновлено: " +
                       $"{replacement.OldSerial} -> {replacement.NewSerial}.\n";
            }
            else
            {
                _boxTracking.LoadReports(_localDatabaseService.LoadPendingBoxReports());
                Log += $"Коробку № {box.BoxNumber} оновлено: {box.SerialNumbersText}\n";
                if (box.IsSynced)
                    Log += "Коробку вже відправлено на сервер: сервер оновить її під час синхронізації заміни.\n";
            }

            LoadLocalDataForCurrentTab();
            if (!_currentUser.IsOffline)
                ScheduleBackgroundSync();
        }

        private sealed record PendingReplacement(string OldSerial, string NewSerial);

        /// <summary>
        /// Перед запуском звіряє SHA-256 файлів прошивки з бібліотекою на сервері (без зв'язку —
        /// зі збереженою копією). Невідомою прошивкою не шиємо: сервер не прийме реєстрацію (422).
        /// </summary>
        private async Task<bool> VerifyFirmwareInLibrary(string title, params string[] firmwarePaths)
        {
            // Перевірка чекає на сервер: на цей час кнопки запуску заблоковано, інакше другий
            // запуск змінив би режим уже запущеного циклу.
            if (IsBusy || _isClosed)
                return false;
            _startCancelled = false;
            _loadingData = true;
            IsBusy = true;
            try
            {
                return await VerifyFirmwareInLibraryCore(title, firmwarePaths);
            }
            finally
            {
                _loadingData = false;
                IsBusy = false;
            }
        }

        private async Task<bool> VerifyFirmwareInLibraryCore(string title, string[] firmwarePaths)
        {
            _verifiedFirmware.Clear();
            bool online = !_currentUser.IsOffline;
            foreach (string path in firmwarePaths
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                FirmwareCheckResult result = await Task.Run(() => _firmwareLibraryGuard.Check(path, online));
                if (_isClosed)
                    return false;
                if (_startCancelled)
                {
                    _verifiedFirmware.Clear();
                    Status = "Stopped";
                    Log += "=== ЗУПИНЕНО ===\n";
                    return false;
                }
                Log += (result.Allowed ? "FIRMWARE CHECK: " : "FIRMWARE CHECK ERROR: ") + result.Message + "\n";
                if (!result.Allowed)
                {
                    _verifiedFirmware.Clear();
                    Status = "Firmware not in library";
                    MessageBox.Show(result.Message, title, MessageBoxButton.OK, MessageBoxImage.Error);
                    return false;
                }

                _verifiedFirmware[System.IO.Path.GetFullPath(path)] = result.Checksum;
            }

            return true;
        }

        /// <summary>
        /// Перед кожною платою: файл прошивки той самий, що перевірили за бібліотекою. Інший файл,
        /// вибраний уже під час циклу, перевіряється за бібліотекою тут.
        /// Без реєстрації плати (пробні прошивки) або без перевірки на старті (службові виклики
        /// циклу) нічого не робить.
        /// </summary>
        private async Task EnsureFirmwareVerified(string firmwarePath)
        {
            if (_skipFlashRegistration || _verifiedFirmware.Count == 0 || string.IsNullOrWhiteSpace(firmwarePath))
                return;

            string fileName = System.IO.Path.GetFileName(firmwarePath);
            string fullPath = System.IO.Path.GetFullPath(firmwarePath);
            if (!_verifiedFirmware.TryGetValue(fullPath, out string? expected))
            {
                bool online = !_currentUser.IsOffline;
                FirmwareCheckResult result = await Task.Run(() => _firmwareLibraryGuard.Check(firmwarePath, online));
                RunToken.ThrowIfCancellationRequested();
                if (!result.Allowed)
                    throw new FirmwareNotVerifiedException(result.Message + "\nЦикл зупинено.");

                Log += "FIRMWARE CHECK: " + result.Message + "\n";
                expected = result.Checksum;
                _verifiedFirmware[fullPath] = expected;
            }

            string actual = System.IO.File.Exists(firmwarePath)
                ? FirmwareLibraryGuard.ComputeChecksum(firmwarePath)
                : string.Empty;
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                throw new FirmwareNotVerifiedException(
                    $"Файл прошивки «{fileName}» змінився після перевірки за бібліотекою. " +
                    "Цикл зупинено; запустіть його знову, щоб перевірити прошивку.");
        }

        /// <summary>
        /// Реєструє плату через API або локально, якщо API недоступний.
        /// </summary>
        private sealed class RegistrationException(string message, Exception inner)
            : Exception(message, inner);

        private async Task RegisterDeviceInDatabase(string firmwarePath)
        {
            if (_workMode == WorkMode.TestFirmware)
                return;

            if (_pendingReplacement != null && _workMode == WorkMode.Production)
            {
                await SaveBoardReplacement(_pendingReplacement, firmwarePath);
                return;
            }

            if (_pendingBoxAddition != null && _workMode == WorkMode.Production)
            {
                SaveBoxAddition(firmwarePath);
                return;
            }

            ProductionBoxState? boxState = null;
            BoxReport? completedBox = null;
            bool alreadyInBox = false;
            if (_workMode == WorkMode.Production)
            {
                var pendingBox = new BoxTrackingService();
                pendingBox.Restore(_boxTracking.GetState(BoxQuantity, FirmwareName));
                string serial = GetCurrentBoardSerial();
                // A board already packed (this box or a closed one) is only reflashed: it is not
                // counted again and does not go into the box a second time.
                BoxReport? packedIn = pendingBox.ContainsBoard(serial)
                    ? null
                    : _localDatabaseService.LoadPendingBoxReports()
                        .FirstOrDefault(report => BoxReportEditor.Contains(report, serial));
                alreadyInBox = packedIn != null || pendingBox.ContainsBoard(serial);
                if (alreadyInBox)
                    Log += packedIn != null
                        ? $">>> Плата {serial} уже є в коробці № {packedIn.BoxNumber}: прошивку оновлено, у поточну коробку не додано\n"
                        : $">>> Плата {serial} уже є в поточній коробці: прошивку оновлено, кількість не змінено\n";
                else
                    completedBox = pendingBox.RegisterFlashedBoard(BoxQuantity, serial, FirmwareName);
                if (completedBox != null)
                    pendingBox.NextBox();
                boxState = pendingBox.GetState(BoxQuantity, FirmwareName);
            }

            try
            {
                _localDatabaseService.SaveFlashedBoard(
                    _currentUser.Id, GetCurrentOrderIdForLocalRegistration(),
                    GetCurrentBoardSerial(), GetCurrentMcuId(), GetCurrentMcuName(),
                    GetCurrentFirmwareName(firmwarePath), GetCurrentRegistrationType(),
                    _reworkProductName, firmwarePath, boxState, completedBox);
            }
            catch (Exception ex)
            {
                throw new RegistrationException(
                    $"Плату {GetCurrentBoardSerial()} прошито, але не зареєстровано. " +
                    "Цикл зупинено; перевірте локальну базу перед продовженням.", ex);
            }

            if (boxState != null)
            {
                _boxTracking.Restore(boxState);
                _completedBox = completedBox;
                NotifyProductionBoxChanged();
            }
            if (!alreadyInBox)
                IncrementTodayCounter(GetCurrentRegistrationType());
            LoadLocalDataForCurrentTab();
            if (!_currentUser.IsOffline)
                ScheduleBackgroundSync();
        }

        private string GetCurrentOrderIdForLocalRegistration()
        {
            return _workMode == WorkMode.Reflash ? ReworkOrderId : string.Empty;
        }

        private string GetCurrentRegistrationType()
        {
            return _workMode switch
            {
                WorkMode.TestFirmware => TestRegistrationType,
                WorkMode.Reflash => ReworkRegistrationType,
                _ => ProductionRegistrationType
            };
        }

        private string GetCurrentFirmwareName(string firmwarePath)
        {
            string firmwareName = _workMode == WorkMode.Reflash
                ? ReworkFirmwareName
                : FirmwareName;

            return string.IsNullOrWhiteSpace(firmwareName) && !string.IsNullOrWhiteSpace(firmwarePath)
                ? System.IO.Path.GetFileNameWithoutExtension(firmwarePath)
                : firmwareName;
        }

        private string GetCurrentMcuId()
        {
            if (!string.IsNullOrWhiteSpace(_diagnosticsParser.LastMcuSerial))
                return _diagnosticsParser.LastMcuSerial;

            return string.Empty;
        }

        private string GetCurrentMcuName()
        {
            if (!string.IsNullOrWhiteSpace(_firmwareService.LastMcuName))
                return _firmwareService.LastMcuName;

            return GetFallbackMcuName();
        }

        private string GetFallbackMcuName()
        {
            return _currentDeviceType switch
            {
                "G0" => "STM32G0",
                "C0" => "STM32C0",
                _ => _currentDeviceType
            };
        }

        private void IncrementTodayCounter(string registrationType)
        {
            switch (registrationType)
            {
                case TestRegistrationType:
                    _testedToday++;
                    break;

                case ReworkRegistrationType:
                    _reflashedToday++;
                    break;

                default:
                    _flashedToday++;
                    break;
            }

            OnPropertyChanged(nameof(FlashedToday));
        }

        /// <summary>
        /// Показує звіт завершеної коробки та обробляє вибір оператора.
        /// </summary>
        private async Task ShowBoxCompletedWindow(BoxReport report)
        {
            var window = new global::FCatFlasher.BoxCompletedWindow
            {
                Owner = Application.Current.MainWindow,
                DataContext = report
            };

            window.ShowDialog();

            if (window.Result == global::FCatFlasher.BoxCompletedResult.Print)
            {
                MessageBox.Show("Тут буде друк етикетки");
            }

            if (window.Result == global::FCatFlasher.BoxCompletedResult.Finish)
            {
                ResetProductionBoxTimer();
                RequestStop();
                return;
            }

            ResetProductionBoxTimer();
            LoadLocalDataForCurrentTab();
        }

        /// <summary>
        /// Завантажує збережені налаштування у властивості ViewModel.
        /// </summary>
        private void LoadSettings()
        {
            var settings = _settingsService.Load();

            SelectedComPort = settings.SelectedComPort;
            FirmwarePath = settings.FirmwarePath;
            FirmwareName = settings.FirmwareName;
            ReworkFirmwareName = settings.ReworkFirmwareName;
            BoxQuantity = settings.BoxQuantity;
            G0FirmwarePath = settings.G0FirmwarePath;
            C0FirmwarePath = settings.C0FirmwarePath;
            ReworkOrderId = settings.ReworkOrderId;
            ReworkTaskId = settings.ReworkTaskId;
            TestFirmwareDirectory = settings.TestFirmwareDirectory;
            ApiBaseUrl = settings.ApiBaseUrl;
            FastRdp = settings.FastRdp;
            FixturePwm = settings.FixturePwm;
            ProductionFromTasks = settings.ProductionFromTasks;
        }

        /// <summary>
        /// Зберігає налаштування після завершення початкового завантаження.
        /// </summary>
        private void SaveSettings()
        {
            if (!_settingsLoaded)
                return;

            _settingsService.Save(new Models.AppSettings
            {
                SelectedComPort = SelectedComPort,
                FirmwarePath = FirmwarePath,
                FirmwareName = FirmwareName,
                ReworkFirmwareName = ReworkFirmwareName,
                BoxQuantity = BoxQuantity,
                G0FirmwarePath = G0FirmwarePath,
                C0FirmwarePath = C0FirmwarePath,
                ReworkOrderId = ReworkOrderId,
                ReworkTaskId = ReworkTaskId,
                TestFirmwareDirectory = TestFirmwareDirectory,
                ApiBaseUrl = ApiBaseUrl,
                FastRdp = FastRdp,
                FixturePwm = FixturePwm,
                ProductionFromTasks = ProductionFromTasks
            });
        }

        private void ResetUniqueFlashedCounter()
        {
            if (_workMode == WorkMode.Reflash)
                _reflashUniqueBoardCounter.Reset();
            else if (_workMode == WorkMode.Production)
                _productionUniqueBoardCounter.Reset();

            OnPropertyChanged(nameof(UniqueFlashedSinceStart));
        }

        /// <summary>
        /// Оновлює лічильник унікально прошитих плат для активного режиму.
        /// </summary>
        private void RegisterUniqueFlashedBoard()
        {
            UniqueBoardCounter counter = _workMode == WorkMode.Reflash
                ? _reflashUniqueBoardCounter
                : _productionUniqueBoardCounter;

            if (counter.Register(GetCurrentBoardSerial(), GetCurrentMcuId()))
                OnPropertyChanged(nameof(UniqueFlashedSinceStart));
        }

    }
}
