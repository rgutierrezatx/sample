using Caliburn.Micro;

namespace YourApp.Models
{
    /// <summary>State of one sensor on the machine drawing.</summary>
    public enum SensorState
    {
        Ok,
        Warning,
        Fault,
        Off
    }

    /// <summary>What the status line at the top of the machine card shows, most serious first.</summary>
    public enum MachineStatus
    {
        Idle,
        Running,

        /// <summary>Something in Needs attention, but no fault.</summary>
        Attention,

        /// <summary>A sensor is in Fault.</summary>
        Fault
    }

    /// <summary>The sensors shown on the drawing. The view binds to "{name}Sensor", e.g. TraySensor.</summary>
    public enum MachineSensor
    {
        Hopper,

        /// <summary>The barcode reader beside the wheel.</summary>
        Reader,

        /// <summary>The RFID reader directly above the wheel.</summary>
        Rfid,

        /// <summary>The output tray, where good cards go.</summary>
        Tray,

        /// <summary>The reject tray, where rejected cards go instead.</summary>
        RejectTray,

        /// <summary>The card counter as a whole: machine errors that don't name a part. It has no dot, only alerts and the status line.</summary>
        Machine
    }

    public enum RunMode
    {
        Count,
        Verify
    }

    public enum RunStage
    {
        Ready,
        Running,
        Stopped
    }

    /// <summary>One row in the reads grid.</summary>
    public class CardReadRow
    {
        public long Sequence { get; set; }
        public string Barcode { get; set; }
        public string RfidType { get; set; }
        public string Epc { get; set; }
        public string Tid { get; set; }
        public bool IsRejected { get; set; }

        /// <summary>Text for the Result column. The view model fills it in if the service leaves it empty.</summary>
        public string Result { get; set; }
    }

    /// <summary>What a KPI number means, so the view can colour it. The colours live in OperatorStyles.xaml (KpiTemplate).</summary>
    public enum KpiTone
    {
        Normal,
        Good,
        Bad,
        Warning
    }

    /// <summary>One figure in the run header (Cards/hr, Time left, ...).</summary>
    public class Kpi : PropertyChangedBase
    {
        private string value = "—";
        private KpiTone tone;

        public Kpi(string label, KpiTone tone = KpiTone.Normal)
        {
            Label = label;
            this.tone = tone;
        }

        public string Label { get; }

        public string Value
        {
            get { return value; }
            set { this.value = value; NotifyOfPropertyChange(); }
        }

        public KpiTone Tone
        {
            get { return tone; }
            set { tone = value; NotifyOfPropertyChange(); }
        }
    }

    /// <summary>One entry in Needs attention.</summary>
    public class AlertItem
    {
        public MachineSensor Sensor { get; set; }
        public string Text { get; set; }
        public string ActionText { get; set; }
        public bool IsWarning { get; set; }
    }

    /// <summary>Where a finished run can be sent (rows in your DB).</summary>
    public class Destination
    {
        public Destination(string key, string name)
        {
            Key = key;
            Name = name;
        }

        public string Key { get; }
        public string Name { get; }
        public string DisplayName => "Send to " + Name;
    }

    public class ManifestInfo
    {
        public string Id { get; set; }
        public int CardCount { get; set; }
    }
}
