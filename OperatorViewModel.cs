using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using Caliburn.Micro;
using GDIT.CardCounter.Client;
using GDIT.CardCounter.Contracts;
using YourApp.Models;
using YourApp.Services;

namespace YourApp.ViewModels
{
    /// <summary>
    /// The operator screen: set up (Count/Verify, manifest), run (start/stop), finish (send, export),
    /// plus live machine state and card reads.
    /// </summary>
    /// <remarks>
    /// Layout of this file:
    ///   1. Constants and fields, grouped by what they hold
    ///   2. Constructor and lifecycle (activate/deactivate)
    ///   3. Public: what the view binds to, in screen order (status line, steps, Set up, Run, Finish,
    ///      machine, Needs attention, reads, All reads drawer). Each region has its properties, then its actions.
    ///   4. Private: client events, loading from the service, run actions, reads, machine and alerts,
    ///      KPIs, export, small utilities.
    /// </remarks>
    public class OperatorViewModel : Screen
    {
        #region Constants

        private const int recentRowCount = 4;

        // Tray sizes in cards. Set these to the real machine's.
        private const int trayCapacity = 500;
        private const int rejectTrayCapacity = 100;
        private const int trayWarningPercent = 90;

        // Inside length of the tray magazines in the drawing (OperatorView.xaml): cards stack from the far end towards the wheel.
        private const double trayStackWidth = 88.0;

        // The drawn wheel: 4 arms, so one turn moves 4 cards. Its speed follows the run's cards/hr, kept between
        // these limits so it never crawls or blurs. Before there is a rate it turns at the default.
        private const int wheelArms = 4;
        private const double defaultSecondsPerTurn = 2.4;
        private const double fastestSecondsPerTurn = 0.5;
        private const double slowestSecondsPerTurn = 4.0;

        // How often to try the service again while it can't be reached. Once connected, the client reconnects by itself.
        private static readonly TimeSpan connectRetryInterval = TimeSpan.FromSeconds(5);

        // The parts of the machine whose dots follow the hardware link. The trays follow their card estimate instead.
        private static readonly MachineSensor[] linkedSensors =
            { MachineSensor.Hopper, MachineSensor.Reader, MachineSensor.Rfid, MachineSensor.Machine };

        #endregion

        #region Fields

        // ---- Services ----
        private readonly CardCounterClient cardCounterClient;
        private readonly IManifestPicker manifestPicker;
        private readonly DispatcherTimer timer;
        private readonly DispatcherTimer connectTimer;

        // ---- The run on screen ----
        private RunStage stage = RunStage.Ready;
        private RunMode mode = RunMode.Verify;
        private ManifestInfo manifest;
        private Guid? runId;
        private DateTime startedUtc;
        private DateTime stoppedUtc;
        private int matched;
        private int rejected;
        private Destination sentTo;
        private bool exported;

        // A stopped run the service still had when the app started. Offered in Set up until it is loaded or a new run starts.
        private CardCounterRun lastRun;

        // ---- Busy and loading flags ----
        private bool isBusy;
        private bool isLoading;
        private bool isConnecting;

        // True while fetching the machine status and the run from the service (at launch, or after a reconnect).
        private bool syncing;

        // True once the first sync has finished. Only the first one reports a failed load; later ones retry quietly.
        private bool hasSynced;

        // ---- Reads ----
        private readonly BindableCollection<CardReadRow> allReads = new BindableCollection<CardReadRow>();

        // Cards that arrive while syncing with the service. Added once the run has loaded.
        private readonly List<CardReadRow> pendingReads = new List<CardReadRow>();

        // Sequence numbers already on screen, so a card in both the loaded run and the live events is only added once.
        private readonly HashSet<long> seenSequences = new HashSet<long>();

        // Rejected cards that arrived live. Only goes up, so a reset, a mode switch or loading a run never animates a card.
        private int liveRejects;
        private bool showMatched = true;
        private bool showAllReads;
        private string searchText = string.Empty;

        // ---- Finish ----
        private Destination selectedDestination;
        private string finishMessage = string.Empty;

        // ---- Machine ----
        private readonly Dictionary<MachineSensor, SensorState> sensors = new Dictionary<MachineSensor, SensorState>();
        private int trayPercent;
        private int rejectTrayPercent;
        private int cardsInTray;
        private int cardsInRejectTray;
        private double wheelSecondsPerTurn = defaultSecondsPerTurn;

        // ---- KPI tiles ----
        private Kpi kpiRate;
        private Kpi kpiTime;
        private Kpi kpiMatched;
        private Kpi kpiRejected;
        private Kpi kpiUnseen;

        #endregion

        #region Constructor and lifecycle

        public OperatorViewModel(CardCounterClient cardCounterClient, IManifestPicker manifestPicker)
        {
            this.cardCounterClient = cardCounterClient;
            this.manifestPicker = manifestPicker;
            DisplayName = "Operator";

            foreach (MachineSensor sensor in Enum.GetValues(typeof(MachineSensor)))
            {
                sensors[sensor] = SensorState.Off;
            }

            Destinations = new BindableCollection<Destination>
            {
                new Destination("production", "Production"),
                new Destination("safe", "Safe"),
                new Destination("vault", "Vault")
            };
            selectedDestination = Destinations[0];

            AllReadsView = CollectionViewSource.GetDefaultView(allReads);
            AllReadsView.Filter = filterRead;

            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (sender, e) => updateKpis();

            connectTimer = new DispatcherTimer { Interval = connectRetryInterval };
            connectTimer.Tick += async (sender, e) => await connectAsync();

            buildKpis();
        }

        // Caliburn.Micro 4. On 3.x use OnActivate() / OnDeactivate(bool close) instead.
        protected override async Task OnActivateAsync(CancellationToken cancellationToken)
        {
            await base.OnActivateAsync(cancellationToken);

            cardCounterClient.CardCounted += onCardCounted;
            cardCounterClient.CardCounterErrorOccurred += onMachineError;
            cardCounterClient.CardCounterStateChanged += onMachineStateChanged;
            cardCounterClient.ConnectionStateChanged += onHardwareConnectionChanged;
            cardCounterClient.ServiceConnectionStateChanged += onServiceConnectionChanged;
            cardCounterClient.RunEnded += onRunEnded;

            if (isServiceConnected)
            {
                await syncAsync();
            }
            else
            {
                // Connecting raises CardCounterStateChanged (IsSynchronization), which runs the sync.
                await connectAsync();
            }
        }

        protected override async Task OnDeactivateAsync(bool close, CancellationToken cancellationToken)
        {
            cardCounterClient.CardCounted -= onCardCounted;
            cardCounterClient.CardCounterErrorOccurred -= onMachineError;
            cardCounterClient.CardCounterStateChanged -= onMachineStateChanged;
            cardCounterClient.ConnectionStateChanged -= onHardwareConnectionChanged;
            cardCounterClient.ServiceConnectionStateChanged -= onServiceConnectionChanged;
            cardCounterClient.RunEnded -= onRunEnded;
            timer.Stop();
            connectTimer.Stop();

            await base.OnDeactivateAsync(close, cancellationToken);
        }

        #endregion

        #region Public: status line and counter

        public bool IsRunning => stage == RunStage.Running;

        /// <summary>
        /// The most serious thing going on, for the status line: a fault, then anything needing attention,
        /// then whether a run is going. This replaces a stack light on the drawing.
        /// </summary>
        public MachineStatus Status
        {
            get
            {
                if (HasFault) return MachineStatus.Fault;
                if (HasAlerts) return MachineStatus.Attention;
                return IsRunning ? MachineStatus.Running : MachineStatus.Idle;
            }
        }

        /// <summary>The status line text, e.g. "Fault: RFID reader fault" or "Needs attention: Output tray is nearly full (+1 more)".</summary>
        public string StateLabel
        {
            get
            {
                switch (Status)
                {
                    case MachineStatus.Fault:
                        var fault = Alerts.FirstOrDefault(a => !a.IsWarning);
                        var faulted = sensors.First(s => s.Value == SensorState.Fault).Key;
                        return "Fault: " + (fault != null ? fault.Text : sensorName(faulted)) + moreAlerts(fault != null ? 1 : 0);
                    case MachineStatus.Attention:
                        return "Needs attention: " + Alerts[0].Text + moreAlerts(1);
                }

                switch (stage)
                {
                    case RunStage.Running:
                        return mode == RunMode.Verify ? "Verifying" : "Counting";
                    case RunStage.Stopped:
                        return "Stopped";
                    default:
                        return "Ready";
                }
            }
        }

        public string CountText => (matched + rejected).ToString("N0");

        public string OfText => IsVerify && manifest != null ? $"of {manifest.CardCount:N0} cards" : "cards";

        /// <summary>0–100: matched cards against the manifest (Verify only).</summary>
        public double Progress => IsVerify && manifest != null && manifest.CardCount > 0
            ? Math.Min(100.0, matched * 100.0 / manifest.CardCount)
            : 0.0;

        public BindableCollection<Kpi> Kpis { get; } = new BindableCollection<Kpi>();

        #endregion

        #region Public: step highlighting

        public bool SetupActive => stage == RunStage.Ready;
        public bool RunActive => stage == RunStage.Running;
        public bool FinishActive => stage == RunStage.Stopped;

        public string SetupNote => stage == RunStage.Ready ? "Choose a mode" : (IsVerify ? "Verify" : "Count");

        public string RunNote
        {
            get
            {
                if (stage == RunStage.Running) return "Running";
                if (stage == RunStage.Stopped) return "Done";
                return IsVerify && manifest == null ? "Choose a manifest first" : "Ready";
            }
        }

        public string FinishNote
        {
            get
            {
                if (stage != RunStage.Stopped) return "After the run stops";
                return sentTo != null ? "Sent to " + sentTo.Name : "Send or export";
            }
        }

        #endregion

        #region Public: 1 Set up

        /// <summary>Radio buttons push false to the unchecked one, so only "true" is acted on.</summary>
        public bool IsCount
        {
            get { return mode == RunMode.Count; }
            set { if (value) setMode(RunMode.Count); }
        }

        public bool IsVerify
        {
            get { return mode == RunMode.Verify; }
            set { if (value) setMode(RunMode.Verify); }
        }

        public bool CanChangeSetup => stage == RunStage.Ready && !isBusy;

        public string ManifestSummary => manifest == null ? "None chosen" : $"{manifest.Id} · {manifest.CardCount:N0}";

        /// <summary>Shows "Load last run" in Set up: the machine was stopped with a run on it when the app started.</summary>
        public bool HasLastRun => lastRun != null && stage == RunStage.Ready && !isBusy;

        /// <summary>e.g. "Count · 510 cards · stopped 2:32 PM".</summary>
        public string LastRunSummary
        {
            get
            {
                if (lastRun == null) return string.Empty;
                var text = modeOf(lastRun) + " · " + (lastRun.Cards?.Count ?? 0).ToString("N0") + " cards";
                DateTimeOffset? ended = lastRun.Summary?.EndedUtc;
                if (ended.HasValue)
                {
                    var stopped = ended.Value.LocalDateTime;
                    text += " · stopped " + (stopped.Date == DateTime.Today ? stopped.ToString("t") : stopped.ToString("g"));
                }
                return text;
            }
        }

        public async Task ChangeManifest()
        {
            var picked = await manifestPicker.PickAsync(manifest);
            if (picked == null) return;

            manifest = picked;
            updateKpis();
            Refresh();
        }

        /// <summary>Loads the stopped run into the screen, as if the run had just stopped, so it can be checked, sent or exported.</summary>
        public void LoadLastRun()
        {
            var run = lastRun;
            if (run == null || stage != RunStage.Ready) return;
            lastRun = null;

            applyRun(run);
            setStage(RunStage.Stopped);
            setStoppedTime(run.Summary);
            updateKpis();
            Refresh();
        }

        #endregion

        #region Public: 2 Run

        public string RunLabel
        {
            get
            {
                switch (stage)
                {
                    case RunStage.Running:
                        return "Stop run";
                    case RunStage.Stopped:
                        return "Set up new run";
                    default:
                        return "Start run";
                }
            }
        }

        public bool CanRunAction => !isBusy;

        public async Task RunAction()
        {
            switch (stage)
            {
                case RunStage.Ready:
                    await startAsync();
                    break;
                case RunStage.Running:
                    await stopAsync();
                    break;
                default:
                    newRun();
                    break;
            }
        }

        #endregion

        #region Public: 3 Finish

        public BindableCollection<Destination> Destinations { get; }

        public Destination SelectedDestination
        {
            get { return selectedDestination; }
            set { selectedDestination = value; NotifyOfPropertyChange(); NotifyOfPropertyChange(nameof(CanSend)); }
        }

        public string FinishMessage
        {
            get { return finishMessage; }
            set { finishMessage = value; NotifyOfPropertyChange(); }
        }

        public bool CanSend => stage == RunStage.Stopped && sentTo == null && !isBusy
            && selectedDestination != null && matched + rejected > 0;

        public bool CanExportManifest => stage == RunStage.Stopped && !isBusy && matched + rejected > 0;

        public async Task Send()
        {
            if (!isServiceConnected)
            {
                MessageBox.Show("The service isn't connected, so the run can't be sent yet.", "Can't send",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var destination = selectedDestination;
            setBusy(true);
            try
            {
                await sendRunAsync(runId, destination.Key);
                sentTo = destination;
                FinishMessage = $"Sent {matched + rejected:N0} cards to {destination.Name}.";
                NotifyOfPropertyChange(nameof(FinishNote));
            }
            catch (Exception ex)
            {
                MessageBox.Show("The run wasn't sent.\n\n" + ex.Message, "Send failed",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                setBusy(false);
            }
        }

        /// <summary>Writes the run's reads to Documents\Ixion\Manifests as a tab-separated .txt.</summary>
        public async Task ExportManifest()
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Ixion", "Manifests");
            var path = Path.Combine(folder, $"Run_{safeFileName(runId?.ToString() ?? "local")}_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
            var text = buildManifestText();

            setBusy(true);
            try
            {
                await Task.Run(() =>
                {
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(path, text, Encoding.UTF8);
                });
                exported = true;
                FinishMessage = "Saved " + path;
            }
            catch (Exception ex)
            {
                MessageBox.Show("The manifest wasn't saved.\n\n" + ex.Message, "Export failed",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                setBusy(false);
            }
        }

        #endregion

        #region Public: machine

        public SensorState HopperSensor => sensors[MachineSensor.Hopper];
        public SensorState ReaderSensor => sensors[MachineSensor.Reader];
        public SensorState RfidSensor => sensors[MachineSensor.Rfid];
        public SensorState TraySensor => sensors[MachineSensor.Tray];
        public SensorState RejectTraySensor => sensors[MachineSensor.RejectTray];

        public string TrayLabel => $"Output tray · {trayPercent}%";
        public string RejectTrayLabel => $"Reject tray · {rejectTrayPercent}%";

        /// <summary>Length of the card stack drawn in each tray magazine (the inside is 88 px long).</summary>
        public double TrayFillWidth => trayStackWidth * trayPercent / 100.0;

        public double RejectTrayFillWidth => trayStackWidth * rejectTrayPercent / 100.0;

        /// <summary>How long the drawn wheel takes per turn, from the run's cards/hr (bound to CountingWheel.SecondsPerTurn).</summary>
        public double WheelSecondsPerTurn => wheelSecondsPerTurn;

        /// <summary>
        /// Sets a sensor's state from anywhere (any thread): recolours its dot and adds or clears its
        /// Needs attention entry. Use this rather than writing to the sensors dictionary directly.
        /// </summary>
        public void SetSensor(MachineSensor sensor, SensorState state, string message = null)
        {
            Execute.OnUIThread(() =>
            {
                sensors[sensor] = state;
                NotifyOfPropertyChange(sensor + "Sensor");
                NotifyOfPropertyChange(nameof(HasFault));
                notifyStatus();
                updateAlert(sensor, state, message);
            });
        }

        /// <summary>The operator emptied the output tray.</summary>
        public void EmptyTray()
        {
            cardsInTray = 0;
            setTrayLevel(false, 0);
        }

        /// <summary>The operator emptied the reject tray.</summary>
        public void EmptyRejectTray()
        {
            cardsInRejectTray = 0;
            setTrayLevel(true, 0);
        }

        #endregion

        #region Public: Needs attention

        public BindableCollection<AlertItem> Alerts { get; } = new BindableCollection<AlertItem>();

        public bool HasAlerts => Alerts.Count > 0;

        /// <summary>True while any sensor is in Fault.</summary>
        public bool HasFault => sensors.Values.Any(s => s == SensorState.Fault);

        /// <summary>
        /// "Emptied" on a tray alert resets that tray. "Dismiss" on a warning clears it (the machine doesn't
        /// say when a warning is over). A fault's alert is hidden, but the fault stays until the machine recovers.
        /// </summary>
        public void Acknowledge(AlertItem alert)
        {
            if (alert.Sensor == MachineSensor.Tray)
            {
                EmptyTray();
                return;
            }
            if (alert.Sensor == MachineSensor.RejectTray)
            {
                EmptyRejectTray();
                return;
            }
            if (alert.IsWarning)
            {
                SetSensor(alert.Sensor, SensorState.Ok);
                return;
            }

            Alerts.Remove(alert);
            NotifyOfPropertyChange(nameof(HasAlerts));
            notifyStatus();
        }

        #endregion

        #region Public: reads

        /// <summary>The newest few reads for the selected tab, for the strip under the machine.</summary>
        public BindableCollection<CardReadRow> RecentReads { get; } = new BindableCollection<CardReadRow>();

        public bool ShowMatched
        {
            get { return showMatched; }
            set
            {
                if (!value || showMatched) return;
                showMatched = true;
                onTabChanged();
            }
        }

        public bool ShowRejected
        {
            get { return !showMatched; }
            set
            {
                if (!value || !showMatched) return;
                showMatched = false;
                onTabChanged();
            }
        }

        public string MatchedTabTitle => IsVerify ? "Matched" : "Counted";
        public string MatchedCount => matched.ToString("N0");
        public string RejectedCount => rejected.ToString("N0");

        /// <summary>Rejected cards that arrived live while the screen is open. The drawing sends a card to the reject tray each time it goes up.
        /// It never goes down, and loading a run doesn't change it, so neither animates a card.</summary>
        public int LiveRejectCount => liveRejects;

        #endregion

        #region Public: All reads drawer

        public ICollectionView AllReadsView { get; }

        public bool ShowAllReads
        {
            get { return showAllReads; }
            set { showAllReads = value; NotifyOfPropertyChange(); }
        }

        /// <summary>Matches barcode, EPC or TID. While searching, both tabs are searched.</summary>
        public string SearchText
        {
            get { return searchText; }
            set
            {
                searchText = value ?? string.Empty;
                NotifyOfPropertyChange();
                AllReadsView.Refresh();
            }
        }

        public void ToggleAllReads()
        {
            ShowAllReads = !ShowAllReads;
            if (!ShowAllReads && searchText.Length > 0)
            {
                SearchText = string.Empty;
            }
        }

        #endregion

        #region Private: client events (raised on a background thread, one at a time)

        private void onCardCounted(object sender, CardCountedEventArgs e)
        {
            Execute.OnUIThread(() =>
            {
                // CardsCounted is the card's position in the run, so it matches the loaded run's numbering.
                var row = toRow(e.Card, e.CardsCounted);
                if (isLoading)
                {
                    pendingReads.Add(row);
                }
                else
                {
                    var before = rejected;
                    addRead(row);
                    if (rejected > before)
                    {
                        liveRejects++;
                        NotifyOfPropertyChange(nameof(LiveRejectCount));
                    }
                }
            });
        }

        private void onMachineError(object sender, CardCounterErrorEventArgs e)
        {
            showMachineError(e.Error);
        }

        private void onMachineStateChanged(object sender, CardCounterStateChangedEventArgs e)
        {
            Execute.OnUIThread(() =>
            {
                applyMachineStatus(e.Status);

                if (e.IsSynchronization)
                {
                    // Sent after every connect and reconnect: catch up on anything missed.
                    var _ = syncAsync();
                }
                else if (e.CurrentState == CardCounterState.Running && stage != RunStage.Running && !isBusy)
                {
                    // Started from another client or the machine itself: pick the run up.
                    var _ = syncAsync();
                }
            });
        }

        private void onHardwareConnectionChanged(object sender, CardCounterConnectionChangedEventArgs e)
        {
            Execute.OnUIThread(() => applyMachineStatus(cardCounterClient.CurrentStatus));
        }

        private void onServiceConnectionChanged(object sender, ServiceConnectionStateChangedEventArgs e)
        {
            Execute.OnUIThread(() =>
            {
                NotifyOfPropertyChange(nameof(CanRunAction));

                // The client reconnects by itself after a dropped connection. It only ends up Disconnected
                // if it gave up, so keep trying from here.
                if (e.CurrentState == ServiceConnectionState.Disconnected && IsActive)
                {
                    connectTimer.Start();
                }
            });
        }

        private void onRunEnded(object sender, RunEndedEventArgs e)
        {
            Execute.OnUIThread(() =>
            {
                if (stage == RunStage.Running)
                {
                    setStage(RunStage.Stopped);
                    setStoppedTime(e.Summary);
                    updateKpis();
                }
            });
        }

        #endregion

        #region Private: connecting and loading from the service

        private bool isServiceConnected => cardCounterClient.ServiceConnectionState == ServiceConnectionState.Connected;

        private bool isHardwareConnected => cardCounterClient.CurrentStatus?.ConnectionStatus == CardCounterConnectionStatus.Connected;

        /// <summary>Connects to the service. If it can't be reached, tries again every few seconds until it can.</summary>
        private async Task connectAsync()
        {
            if (isConnecting || cardCounterClient.ServiceConnectionState != ServiceConnectionState.Disconnected) return;
            isConnecting = true;
            try
            {
                await cardCounterClient.ConnectToServiceAsync();
                connectTimer.Stop();
            }
            catch (Exception)
            {
                // The service isn't up yet (or the network is down). Try again shortly.
                connectTimer.Start();
            }
            finally
            {
                isConnecting = false;
            }
        }

        /// <summary>
        /// Catches up with the service: the machine status, then the run. Runs at launch and each time the
        /// connection comes back, so relaunching the app, or a dropped connection, never loses the run.
        /// If the service isn't connected yet, it does nothing; the next connect runs it again.
        /// Cards that arrive meanwhile are held back, then added once the run has loaded (loading it starts
        /// the screen over); anything already loaded is skipped by sequence.
        /// </summary>
        private async Task syncAsync()
        {
            if (syncing || !isServiceConnected) return;
            syncing = true;
            isLoading = true;
            try
            {
                // The client refreshes CurrentStatus on every connect, so no extra call is needed for it.
                applyMachineStatus(cardCounterClient.CurrentStatus);
                await loadCurrentRunAsync(!hasSynced);
                hasSynced = true;
            }
            finally
            {
                syncing = false;
                isLoading = false;
                foreach (var read in pendingReads)
                {
                    addRead(read);
                }
                pendingReads.Clear();
            }
        }

        /// <summary>
        /// Picks up the run from the service: at launch, or after a reconnect to catch cards missed while
        /// disconnected. Only called from syncAsync, which holds back live cards until it is done.
        /// </summary>
        private async Task loadCurrentRunAsync(bool showErrors)
        {
            try
            {
                var run = await cardCounterClient.GetLastRunAsync();
                if (run == null) return;

                if (run.InProgress)
                {
                    // Running now: load it, or reload it with every card so far.
                    applyRun(run);
                    setStage(RunStage.Running);
                }
                else if (stage == RunStage.Running && run.RunId == runId)
                {
                    // The run stopped while we were disconnected: show it stopped, with every card.
                    applyRun(run);
                    setStage(RunStage.Stopped);
                    setStoppedTime(run.Summary);
                    updateKpis();
                }
                else if (stage == RunStage.Ready && run.Cards != null && run.Cards.Count > 0)
                {
                    // The machine was already stopped: offer the run rather than loading it over a fresh screen.
                    lastRun = run;
                    NotifyOfPropertyChange(nameof(HasLastRun));
                    NotifyOfPropertyChange(nameof(LastRunSummary));
                }
            }
            catch (Exception ex)
            {
                // At launch, say so. After a reconnect, stay quiet: the next reconnect tries again.
                if (showErrors)
                {
                    MessageBox.Show("The last run couldn't be loaded.\n\n" + ex.Message, "Load failed",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }

        /// <summary>Puts a run from the service on the screen: its mode, start time and cards. The manifest stays as chosen.</summary>
        private void applyRun(CardCounterRun run)
        {
            // Reloading the run already on screen (after a reconnect): the trays only gain the cards that are new.
            var sameRun = runId.HasValue && run.RunId == runId.Value;
            int trayBefore = cardsInTray, rejectTrayBefore = cardsInRejectTray, matchedBefore = matched, rejectedBefore = rejected;

            resetRun();
            runId = run.RunId;
            mode = modeOf(run);
            startedUtc = run.StartedUtc.UtcDateTime;
            buildKpis();

            if (run.Cards != null)
            {
                // The service keeps the cards in the order they were counted, so card N is sequence N.
                for (var i = 0; i < run.Cards.Count; i++)
                {
                    addRead(toRow(run.Cards[i], i + 1));
                }
            }

            if (sameRun)
            {
                cardsInTray = trayBefore + Math.Max(0, matched - matchedBefore);
                cardsInRejectTray = rejectTrayBefore + Math.Max(0, rejected - rejectedBefore);
                setTrayLevel(false, cardsInTray * 100 / trayCapacity);
                setTrayLevel(true, cardsInRejectTray * 100 / rejectTrayCapacity);
            }
        }

        /// <summary>The run's mode from its RunMode text ("Count" or "Verify"). Anything else keeps the screen's mode.</summary>
        private RunMode modeOf(CardCounterRun run)
        {
            RunMode parsed;
            return Enum.TryParse(run.RunMode, true, out parsed) ? parsed : mode;
        }

        /// <summary>Uses the machine's end time when it gives one, instead of when the screen heard about it.</summary>
        private void setStoppedTime(CardCounterRunSummary summary)
        {
            DateTimeOffset? ended = summary?.EndedUtc;
            if (ended.HasValue) stoppedUtc = ended.Value.UtcDateTime;
        }

        #endregion

        #region Private: run actions and state

        private async Task startAsync()
        {
            var reason = startBlockedReason();
            if (reason != null)
            {
                MessageBox.Show(reason, "Can't start", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            setBusy(true);
            try
            {
                resetRun();
                await cardCounterClient.SetRunModeAsync(mode.ToString());
                await cardCounterClient.StartAsync();
                startedUtc = DateTime.UtcNow;
                setStage(RunStage.Running);
                await loadRunIdAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show("The run didn't start.\n\n" + ex.Message, "Start failed",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                setBusy(false);
            }
        }

        /// <summary>StartAsync doesn't return the run's id, so ask for the run that is now in progress.</summary>
        private async Task loadRunIdAsync()
        {
            try
            {
                var run = await cardCounterClient.GetLastRunAsync();
                if (run != null && run.InProgress)
                {
                    runId = run.RunId;
                    startedUtc = run.StartedUtc.UtcDateTime;
                }
            }
            catch (Exception)
            {
                // Not needed to count. The next reconnect loads the run, id included.
            }
        }

        private string startBlockedReason()
        {
            if (!isServiceConnected) return "The service isn't connected.";
            if (!isHardwareConnected) return "The machine isn't connected.";
            if (IsVerify && manifest == null) return "Choose a manifest before starting a Verify run.";

            var faults = sensors.Where(s => s.Value == SensorState.Fault).Select(s => sensorName(s.Key)).ToList();
            if (faults.Count > 0) return "Clear the fault first: " + string.Join(", ", faults) + ".";

            return null;
        }

        private async Task stopAsync()
        {
            if (!isServiceConnected)
            {
                MessageBox.Show("The service isn't connected, so the stop can't be sent. Use the stop button on the machine.",
                    "Can't stop", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            setBusy(true);
            try
            {
                await cardCounterClient.StopAsync();
                setStage(RunStage.Stopped);
            }
            catch (Exception ex)
            {
                MessageBox.Show("The run didn't stop.\n\n" + ex.Message, "Stop failed",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                setBusy(false);
            }
        }

        /// <summary>Moves the run's cards to Production, Safe or Vault.</summary>
        private Task sendRunAsync(Guid? id, string destinationKey)
        {
            // TODO: CardCounterClient has no call for this. Replace this line with the real one (your DB or another service).
            return Task.FromException(new NotSupportedException("Sending a run isn't set up yet."));
        }

        private void newRun()
        {
            if (matched + rejected > 0 && sentTo == null && !exported)
            {
                var answer = MessageBox.Show("This run hasn't been sent or exported. Set up a new run anyway?",
                    "Run not sent", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes) return;
            }

            resetRun();
            setStage(RunStage.Ready);
        }

        private void resetRun()
        {
            allReads.Clear();
            RecentReads.Clear();
            matched = 0;
            rejected = 0;
            seenSequences.Clear();
            runId = null;
            sentTo = null;
            exported = false;
            startedUtc = default(DateTime);
            stoppedUtc = default(DateTime);
            FinishMessage = string.Empty;
        }

        private void setStage(RunStage value)
        {
            stage = value;
            if (stage == RunStage.Running)
            {
                lastRun = null;   // a new run replaces the one that was offered
                timer.Start();
            }
            else
            {
                timer.Stop();
                if (stage == RunStage.Stopped) stoppedUtc = DateTime.UtcNow;
            }

            updateKpis();
            Refresh();
        }

        private void setMode(RunMode value)
        {
            if (mode == value || stage != RunStage.Ready) return;
            mode = value;
            buildKpis();
            Refresh();
        }

        private void setBusy(bool value)
        {
            isBusy = value;
            NotifyOfPropertyChange(nameof(CanRunAction));
            NotifyOfPropertyChange(nameof(CanChangeSetup));
            NotifyOfPropertyChange(nameof(HasLastRun));
            NotifyOfPropertyChange(nameof(CanSend));
            NotifyOfPropertyChange(nameof(CanExportManifest));
        }

        #endregion

        #region Private: reads

        /// <summary>One card from the client as a grid row. The serial number (Code 39) goes in the Barcode column.</summary>
        private static CardReadRow toRow(CardRecord card, long sequence)
        {
            return new CardReadRow
            {
                Sequence = sequence,
                Barcode = string.IsNullOrEmpty(card.SerialNumber) ? card.Barcode : card.SerialNumber,
                Epc = card.Epc,
                Tid = card.Tid,
                IsRejected = !card.Passed
            };
        }

        private void addRead(CardReadRow card)
        {
            // Skips reads we already have (overlap between the loaded run and live events).
            if (card == null) return;

            // Skip a card only if its sequence number is already on screen, in any order.
            // A card without a sequence number (0) can't be matched, so it is always added.
            if (card.Sequence > 0 && !seenSequences.Add(card.Sequence)) return;

            if (string.IsNullOrEmpty(card.Result))
            {
                card.Result = card.IsRejected
                    ? (IsVerify ? "Not on manifest" : "Rejected")
                    : (IsVerify ? "Matched" : "Counted");
            }

            allReads.Insert(0, card);
            if (card.IsRejected) rejected++;
            else matched++;

            // No tray sensor yet, so estimate the trays from the cards sent to each.
            if (card.IsRejected)
            {
                cardsInRejectTray++;
                setTrayLevel(true, cardsInRejectTray * 100 / rejectTrayCapacity);
            }
            else
            {
                cardsInTray++;
                setTrayLevel(false, cardsInTray * 100 / trayCapacity);
            }

            if (matchesTab(card))
            {
                RecentReads.Insert(0, card);
                if (RecentReads.Count > recentRowCount)
                {
                    RecentReads.RemoveAt(RecentReads.Count - 1);
                }
            }

            NotifyOfPropertyChange(nameof(CountText));
            NotifyOfPropertyChange(nameof(Progress));
            NotifyOfPropertyChange(nameof(MatchedCount));
            NotifyOfPropertyChange(nameof(RejectedCount));
            NotifyOfPropertyChange(nameof(CanSend));
            NotifyOfPropertyChange(nameof(CanExportManifest));
            updateKpis();
        }

        private void onTabChanged()
        {
            NotifyOfPropertyChange(nameof(ShowMatched));
            NotifyOfPropertyChange(nameof(ShowRejected));
            RecentReads.Clear();
            RecentReads.AddRange(allReads.Where(matchesTab).Take(recentRowCount));
            AllReadsView.Refresh();
        }

        private bool matchesTab(CardReadRow card)
        {
            return card.IsRejected != showMatched;
        }

        private bool filterRead(object item)
        {
            var card = (CardReadRow)item;
            if (searchText.Length == 0) return matchesTab(card);

            return contains(card.Barcode) || contains(card.Epc) || contains(card.Tid);
        }

        private bool contains(string value)
        {
            return value != null && value.IndexOf(searchText, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        #endregion

        #region Private: machine, trays and alerts

        /// <summary>
        /// Brings the dots in line with the machine status: the hardware link turns the hopper, readers and
        /// machine on or off, a fault shows its error, and leaving the fault clears it.
        /// </summary>
        private void applyMachineStatus(CardCounterStatus status)
        {
            if (status == null) return;

            var linked = status.ConnectionStatus == CardCounterConnectionStatus.Connected;
            foreach (var sensor in linkedSensors)
            {
                if (!linked)
                {
                    if (sensors[sensor] != SensorState.Off) SetSensor(sensor, SensorState.Off);
                }
                else if (sensors[sensor] == SensorState.Off
                    || (sensors[sensor] == SensorState.Fault && status.State != CardCounterState.Faulted))
                {
                    // Linked again, or recovered from the fault (a Stop clears it).
                    SetSensor(sensor, SensorState.Ok);
                }
            }

            if (linked && status.State == CardCounterState.Faulted && status.LastError != null)
            {
                showMachineError(status.LastError);
            }
        }

        /// <summary>Shows a machine error on the part it names: a warning in amber, anything worse as a fault.</summary>
        private void showMachineError(CardCounterError error)
        {
            if (error == null || !isMachineError(error.Code)) return;

            var state = error.Severity == CardCounterErrorSeverity.Warning ? SensorState.Warning : SensorState.Fault;
            SetSensor(sensorFor(error), state, string.IsNullOrEmpty(error.Message) ? null : error.Message);
        }

        /// <summary>
        /// Errors about the machine itself. The rest (a refused command, a missing role) come back as exceptions from
        /// the command, and the screen already reports those.
        /// </summary>
        private static bool isMachineError(string code)
        {
            return code == CardCounterErrorCodes.MachineError
                || code == CardCounterErrorCodes.ProcessWarning
                || code == CardCounterErrorCodes.RunStopped
                || code == CardCounterErrorCodes.HardwareFault
                || code == CardCounterErrorCodes.HardwareTimeout
                || code == CardCounterErrorCodes.HardwareNotConnected;
        }

        /// <summary>
        /// Which dot an error belongs on. The client gives a code and a message, not a part, so this goes by the
        /// words in the message. Anything it can't place goes on the machine as a whole (alerts and status line only).
        /// </summary>
        private static MachineSensor sensorFor(CardCounterError error)
        {
            if (error.Code == CardCounterErrorCodes.RunStopped) return MachineSensor.Machine;

            var text = (error.Message ?? string.Empty).ToLowerInvariant();
            if (text.Contains("rfid")) return MachineSensor.Rfid;
            if (text.Contains("barcode")) return MachineSensor.Reader;
            if (text.Contains("output tray")) return MachineSensor.Tray;
            if (text.Contains("reject tray")) return MachineSensor.RejectTray;
            if (text.Contains("hopper") || text.Contains("pick")) return MachineSensor.Hopper;
            return MachineSensor.Machine;
        }

        /// <summary>
        /// Updates one tray's level and drawing, and sets its sensor to Warning when nearly full
        /// and Fault when full. A full tray blocks Start until the operator empties it.
        /// </summary>
        private void setTrayLevel(bool reject, int percent)
        {
            percent = Math.Max(0, Math.Min(100, percent));

            var sensor = reject ? MachineSensor.RejectTray : MachineSensor.Tray;
            var name = reject ? "Reject tray" : "Output tray";
            var state = percent >= 100 ? SensorState.Fault
                : percent >= trayWarningPercent ? SensorState.Warning
                : SensorState.Ok;

            // Nothing to do unless the whole percent or the state changes: otherwise the stack
            // animation would restart, and a dismissed alert come back, on every card.
            var oldPercent = reject ? rejectTrayPercent : trayPercent;
            if (percent == oldPercent && sensors[sensor] == state) return;

            if (reject)
            {
                rejectTrayPercent = percent;
                NotifyOfPropertyChange(nameof(RejectTrayLabel));
                NotifyOfPropertyChange(nameof(RejectTrayFillWidth));
            }
            else
            {
                trayPercent = percent;
                NotifyOfPropertyChange(nameof(TrayLabel));
                NotifyOfPropertyChange(nameof(TrayFillWidth));
            }

            if (sensors[sensor] != state)
            {
                SetSensor(sensor, state, state == SensorState.Fault ? name + " is full" : name + " is nearly full");
            }
        }

        /// <summary>
        /// Matches the drawn wheel to the cards/hr rate. Each arm carries one card per turn, so
        /// seconds per turn = 3600 × arms ÷ cards/hr. Rounded to 0.05 s so the view isn't told on every card.
        /// </summary>
        private void setWheelSpeed(double cardsPerHour)
        {
            var seconds = cardsPerHour > 0 ? 3600.0 * wheelArms / cardsPerHour : defaultSecondsPerTurn;
            seconds = Math.Max(fastestSecondsPerTurn, Math.Min(slowestSecondsPerTurn, seconds));
            seconds = Math.Round(seconds * 20) / 20;
            if (seconds == wheelSecondsPerTurn) return;

            wheelSecondsPerTurn = seconds;
            NotifyOfPropertyChange(nameof(WheelSecondsPerTurn));
        }

        private void updateAlert(MachineSensor sensor, SensorState state, string message)
        {
            var existing = Alerts.FirstOrDefault(a => a.Sensor == sensor);
            if (existing != null) Alerts.Remove(existing);

            if (state == SensorState.Warning || state == SensorState.Fault)
            {
                var isWarning = state == SensorState.Warning;
                Alerts.Add(new AlertItem
                {
                    Sensor = sensor,
                    Text = string.IsNullOrEmpty(message) ? $"{sensorName(sensor)} {(isWarning ? "needs checking" : "fault")}" : message,
                    ActionText = sensor == MachineSensor.Tray || sensor == MachineSensor.RejectTray
                        ? "Emptied"
                        : (isWarning ? "Dismiss" : "Acknowledge"),
                    IsWarning = isWarning
                });
            }

            NotifyOfPropertyChange(nameof(HasAlerts));
            notifyStatus();
        }

        private void notifyStatus()
        {
            NotifyOfPropertyChange(nameof(Status));
            NotifyOfPropertyChange(nameof(StateLabel));
        }

        private string moreAlerts(int shown)
        {
            var more = Alerts.Count - shown;
            return more > 0 ? $" (+{more} more)" : "";
        }

        /// <summary>What an operator calls each sensor, for alerts and the status line.</summary>
        private static string sensorName(MachineSensor sensor)
        {
            switch (sensor)
            {
                case MachineSensor.Reader: return "Barcode reader";
                case MachineSensor.Rfid: return "RFID reader";
                case MachineSensor.Tray: return "Output tray";
                case MachineSensor.RejectTray: return "Reject tray";
                case MachineSensor.Machine: return "Card counter";
                default: return sensor.ToString();
            }
        }

        #endregion

        #region Private: KPIs

        private void buildKpis()
        {
            kpiRate = new Kpi("Cards/hr");
            if (mode == RunMode.Verify)
            {
                kpiTime = new Kpi("Time left");
                kpiMatched = new Kpi("Matched", KpiTone.Good);
                kpiRejected = new Kpi("Not on manifest");
                kpiUnseen = new Kpi("Not seen yet");
            }
            else
            {
                kpiTime = new Kpi("Elapsed");
                kpiMatched = new Kpi("Counted", KpiTone.Good);
                kpiRejected = new Kpi("Rejected");
                kpiUnseen = null;
            }

            Kpis.Clear();
            Kpis.Add(kpiRate);
            Kpis.Add(kpiTime);
            Kpis.Add(kpiMatched);
            Kpis.Add(kpiRejected);
            if (kpiUnseen != null) Kpis.Add(kpiUnseen);

            updateKpis();
        }

        private void updateKpis()
        {
            var total = matched + rejected;
            var elapsed = TimeSpan.Zero;
            if (startedUtc != default(DateTime))
            {
                var end = stage == RunStage.Running ? DateTime.UtcNow : stoppedUtc;
                if (end > startedUtc) elapsed = end - startedUtc;
            }

            // Wait a few seconds before showing a rate, so the first cards don't show a silly number.
            var rate = elapsed.TotalSeconds >= 5 ? total / elapsed.TotalHours : 0.0;
            kpiRate.Value = rate > 0 ? rate.ToString("N0") : "—";
            setWheelSpeed(rate);
            kpiMatched.Value = matched.ToString("N0");
            kpiRejected.Value = rejected.ToString("N0");
            kpiRejected.Tone = rejected > 0 ? KpiTone.Bad : KpiTone.Normal;

            if (kpiUnseen != null)
            {
                var remaining = manifest == null ? 0 : Math.Max(0, manifest.CardCount - matched);
                kpiUnseen.Value = remaining.ToString("N0");
                kpiUnseen.Tone = stage == RunStage.Stopped && remaining > 0 ? KpiTone.Warning : KpiTone.Normal;
                kpiTime.Value = stage == RunStage.Running && rate > 0
                    ? formatSpan(TimeSpan.FromHours(remaining / rate))
                    : "—";
            }
            else
            {
                kpiTime.Value = elapsed > TimeSpan.Zero ? formatSpan(elapsed) : "—";
            }
        }

        #endregion

        #region Private: export

        private string buildManifestText()
        {
            var text = new StringBuilder();
            text.AppendLine("Ixion run manifest");
            text.AppendLine("Run:       " + (runId?.ToString() ?? "(none)"));
            text.AppendLine("Mode:      " + mode);
            if (mode == RunMode.Verify && manifest != null)
            {
                text.AppendLine($"Manifest:  {manifest.Id} ({manifest.CardCount:N0} cards)");
            }
            text.AppendLine($"Started:   {startedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
            text.AppendLine($"Stopped:   {stoppedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
            text.AppendLine($"Cards:     {matched + rejected:N0}  ({MatchedTabTitle} {matched:N0}, rejected {rejected:N0})");
            if (sentTo != null) text.AppendLine("Sent to:   " + sentTo.Name);
            text.AppendLine();
            text.AppendLine("#\tBarcode\tRFID Type\tEPC\tTID\tResult");

            // allReads is newest first; the file goes in run order.
            for (var i = allReads.Count - 1; i >= 0; i--)
            {
                var card = allReads[i];
                text.AppendLine($"{card.Sequence}\t{card.Barcode}\t{card.RfidType}\t{card.Epc}\t{card.Tid}\t{card.Result}");
            }

            return text.ToString();
        }

        #endregion

        #region Private: utilities

        private static string formatSpan(TimeSpan span)
        {
            return span.TotalHours >= 1
                ? $"{(int)span.TotalHours}h {span.Minutes:00}m"
                : $"{span.Minutes}m {span.Seconds:00}s";
        }

        private static string safeFileName(string value)
        {
            foreach (var c in Path.GetInvalidFileNameChars())
            {
                value = value.Replace(c, '_');
            }
            return value;
        }

        #endregion
    }
}
