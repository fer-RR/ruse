using System.IO;
using System.Windows;
using NAudio.Wave;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private TimelineService? _timeline;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<
        (string NodeId, int ProcessorIndex, int ParameterIndex), byte> _timelineParameterChanges = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string NodeId, int ProcessorIndex, int ParameterIndex), AudioParameter> _timelineAutomationTargets = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SourceNode> _generatorSources = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ModifierNode> _modifierNodes = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IVst3Processor[]> _timelineInstruments = new();
    private IVst3Processor[][] _timelineInstrumentSnapshot = Array.Empty<IVst3Processor[]>();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _timelineMidiChannels = new();
    private const int TimelineAutomationRingSize = 512;
    private readonly TimelineAutomationWrite[] _timelineAutomationRing =
        new TimelineAutomationWrite[TimelineAutomationRingSize];
    private int _timelineAutomationWrite;
    private int _timelineAutomationRead;
    private long _timelineAutomationDropped;
    private CancellationTokenSource? _timelineAutomationCancel;
    private Task? _timelineAutomationWorker;
    private volatile AudioFileRecorder? _timelineRecorder;
    private string? _timelineRecordingPath;
    private volatile OutputNode? _timelineRecordingOutput;
    private long _timelineRecordingStartSample;
    private int _timelineRecordingLatencyFrames;
    private volatile bool _timelineRecordingActive;
    private bool _timelineRecordingStarting;
    private volatile AudioFileRecorder? _instrumentTakeRecorder;
    private string? _instrumentTakePath;
    private volatile string? _instrumentTakeNodeId;
    private volatile ModifierNode? _instrumentTakeModifier;
    private long _instrumentTakeStartSample;
    private float _instrumentTakeGate = 1f;
    private int _instrumentTakeLatencyFrames;
    private volatile bool _instrumentTakeActive;
    private volatile bool _midiRecordActive;
    private volatile bool _midiBakeActive;
    private volatile string? _midiRecordNodeId;
    private long _midiRecordStartTick;
    private long _midiRecordStartSample;
    private long _midiRecordLimitSample = -1;
    private long _midiRecordEndOverride;
    private long _midiRecordLastPlayhead;
    private int _midiRecordStopRequested;
    private float _midiRecordGate = 1f;
    private int _midiRecordChannelFilter = -1;
    private volatile string? _previewNodeId;
    private float _previewGate = 1f;
    private long _previewUntilTicks;
    private bool _previewRoutingHintShown;
    private readonly object _midiRecordLock = new();
    private readonly List<TimelineMidiNote> _midiRecordNotes = new();
    private readonly Dictionary<(int Channel, int Note), (long StartSample, int Velocity)> _midiRecordHeld = new();
    private readonly List<TimelineMidiControllerEvent> _midiRecordControllers = new();
    private readonly List<TimelineMidiPitchBendEvent> _midiRecordPitchBends = new();
    private readonly Dictionary<(int Channel, int Controller), (int Value, long Tick)> _midiRecordLastController = new();
    private readonly Dictionary<int, (int Value, long Tick)> _midiRecordLastPitchBend = new();
    private const int MaxRecordedMidiNotes = 20000;
    private const int MaxRecordedMidiEvents = 20000;
    private const int MidiControllerThrottleMs = 8;
    private const int TimelineGainEditCoalesceMs = 500;
    private string? _timelineGainEditTrackId;
    private long _timelineGainEditTicks;
    private bool _timelineBounceActive;
    private int _offlinePrepareCount;

    private bool OfflinePrepareActive => Volatile.Read(ref _offlinePrepareCount) > 0;
    private CancellationTokenSource? _timelineBounceCancel;
    private SourceNode? _timelineMetronomeSource;
    private bool _timelineMetronome;
    private bool _timelineCountInActive;
    private bool _timelineCountInWasMetronome;
    private int _timelineCountInBeats = 4;
    private bool _timelineCountInOnRecord;
    private CancellationTokenSource? _timelineCountInCancel;
    private long _lastPlayheadSample = long.MinValue;
    private bool _lastPlayheadPlaying;

    private readonly record struct TimelineAutomationWrite(
        string NodeId, int ProcessorIndex, int ParameterIndex, float Value);

}






internal sealed class TimelineAutomationPointsPayload
{
    public string TrackId { get; set; } = "";
    public string LaneId { get; set; } = "";
    public List<TimelineAutomationPoint> Points { get; set; } = new();
}