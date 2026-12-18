import { lazy, Suspense, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { useReactFlow } from '@xyflow/react';
import {
  AlertTriangle, ArrowUpDown, AudioLines, ChevronLeft, ChevronRight, Copy, Info, LayoutGrid, Maximize2,
  Pencil, Plus, RefreshCw, Snowflake, Trash2, Unplug, Volume2, VolumeX, X, Zap,
} from './components/icons';
import { isHosted, send, subscribe } from './bridge';
import { createDemoTelemetry, demoCatalog, demoGraph } from './demo';
import { I18nProvider, ensureLanguage, isLanguageLoaded, normalizeLanguage, translate } from './i18n';
import { EMPTY_NODES, emptyCatalog, initialSettings, systemItem } from './appConfig';
import type { CanvasMenu, FrameRemoval, RecorderRemoval, RenamePrompt } from './appConfig';
import { tidyGraphLayout, nearestFreePosition, audioLinkDirection } from './layout';
import { handleGraphDrop } from './graphDrop';
import { catalogKey } from './library';
import {
  SHORTCUTS, hasOpenDialog, hasOpenMenu, isInteractiveTarget,
  isSpaceOwnedByControl, isTimelineTransportTarget, shouldIgnoreShortcut,
} from './shortcuts';
import { ensureThemeStyles } from './themeStyles';
import { getNodeTelemetry, publishTelemetry, setNodeTitles, useUiTelemetry } from './telemetry';
import { setMotionMode, useReducedMotion } from './useReducedMotion';
import { getGraphNodes, updateGraphNodes } from './graphStore';
import Sidebar from './components/Sidebar';
import { StatusBar, TitleBar, Toolbar } from './components/Chrome';
import { ConfirmDialog, DuplicateAudioDialog, PromptDialog, RemoveFrameDialog, StorageFolderDialog, TrayPromptDialog } from './components/Dialogs';
import type { SettingsTab } from './components/SettingsDialog';
import ChainEditorDialog from './components/ChainEditorDialog';
import ConnectPickerDialog from './components/ConnectPickerDialog';
import type { ExplainerId } from './components/Explainers';
import GraphCanvas from './components/GraphCanvas';
import type { FrameHandle } from './components/FrameLayer';
import MixerPanel from './components/MixerPanel';
import TimelineBoundary from './components/TimelineBoundary';
import { loadDiagnosticsLayout, saveDiagnosticsLayout } from './diagnostics';
import type {
  CatalogItem, CatalogSnapshot, ChainEditorRequest, FileAnalysis, FirstRouteResult, FrameModel, GraphSnapshot, HistorySnapshot,
  LinkStateUpdate, MediaListModel, MixerInputStateUpdate, MixerStateUpdate, NodeStateUpdate, SettingsModel, StatusMessage,
  TelemetrySnapshot, LyricsState, ScoreNote, ScoreState,
} from './types';
import {
  isCatalogSnapshot,
  isGraphSnapshot,
  isMediaList,
  isMediaWaveform,
  isSettingsModel,
  isTelemetrySnapshot,
  isTimelineState,
} from './ipcValidation';
import {
  applyLinkState, applyMixerInputStateToFlow, applyMixerInputStateToGraph,
  applyMixerStateToFlow, applyMixerStateToGraph, applyNodeStateToFlow,
  applyNodeStateToGraph, applyParameterUpdates, applySourceState,
} from './bridgeUpdates';
import type { TimelineAutomationTarget, TimelineState } from './timeline';
import { publishTimelinePlayhead, resetTimelinePlayhead } from './timelinePlayhead';

const TimelinePanel = lazy(() => import('./components/TimelinePanel'));
const SettingsDialog = lazy(() => import('./components/SettingsDialog'));
const ExplainerDialog = lazy(() => import('./components/Explainers'));
const WelcomeWizard = lazy(() => import('./components/WelcomeWizard'));
const FirstRouteDialog = lazy(() => import('./components/FirstRouteDialog'));
const SupportReportDialog = lazy(() => import('./components/SupportReportDialog'));
const ProcessPickerDialog = lazy(() => import('./components/ProcessPickerDialog'));
const LyricsPanel = lazy(() => import('./components/LyricsPanel'));
const ScorePanel = lazy(() => import('./components/ScorePanel'));

let scoreStoreModule: Promise<typeof import('./scoreStore')> | null = null;
const loadScoreStore = () => scoreStoreModule ??= import('./scoreStore');

function sendSettings(next: SettingsModel): void {
  const rest: Record<string, unknown> = { ...next };
  delete rest.controlApiUrl;
  delete rest.controlApiToken;
  send('settings', rest);
}

export default function App() {
  const flow = useReactFlow();
  const graphElement = useRef<HTMLDivElement>(null);
  const workspaceRef = useRef<HTMLDivElement>(null);
  const searchRef = useRef<HTMLInputElement>(null);
  const [catalog, setCatalog] = useState<CatalogSnapshot>(isHosted ? emptyCatalog : demoCatalog);
  const [media, setMedia] = useState<MediaListModel>({ folders: [], files: [] });
  const [mediaWaveforms, setMediaWaveforms] = useState<Record<string, number[]>>({});
  const [graph, setGraph] = useState<GraphSnapshot>(isHosted ? { version: 0, nodes: [], links: [], running: false } : demoGraph);
  const [settings, setSettings] = useState<SettingsModel>(initialSettings);
  const [settingsReady, setSettingsReady] = useState(!isHosted);
  const language = normalizeLanguage(settings.uiLanguage);
  const theme = settings.theme;
  const [languageReady, setLanguageReady] = useState(() => isLanguageLoaded(language));
  useEffect(() => {
    if (isHosted && !settingsReady) {
      return;
    }

    try {
      localStorage.setItem('ruse.language', language);
    } catch {
      // Language preload is a hint; the native setting remains authoritative.
    }

    if (isLanguageLoaded(language)) {
      setLanguageReady(true);
      return;
    }

    let cancelled = false;
    setLanguageReady(false);
    void ensureLanguage(language)
      .then(() => {
        if (!cancelled) setLanguageReady(true);
      })
      .catch(async () => {
        if (cancelled) return;
        try {
          await ensureLanguage(language);
          if (!cancelled) setLanguageReady(true);
        } catch {
          // Fall back to English for this session; switching languages retries.
          if (!cancelled) setLanguageReady(true);
        }
      });

    return () => {
      cancelled = true;
    };
  }, [language, settingsReady]);
  const activeLanguage = languageReady ? language : 'en';
  useEffect(() => {
    document.documentElement.lang = activeLanguage;
  }, [activeLanguage]);
  useEffect(() => {
    if (isHosted && !settingsReady) {
      return;
    }

    let cancelled = false;
    void ensureThemeStyles(theme)
      .then(() => {
        if (cancelled) return;
        document.documentElement.dataset.theme = theme;
        try {
          localStorage.setItem('ruse.theme', theme);
        } catch {
          // Storage is only a preload hint; the theme still applies.
        }
      })
      .catch(() => {
        if (!cancelled) document.documentElement.dataset.theme = 'dark';
      });

    return () => {
      cancelled = true;
    };
  }, [theme, settingsReady]);
  const t = useMemo(() => (text: string, vars?: Record<string, string | number>) => translate(activeLanguage, text, vars), [activeLanguage]);
  const ui = useUiTelemetry();
  const running = ui.running || graph.running;
  const [status, setStatus] = useState<StatusMessage>({ text: isHosted ? 'Starting native audio engine.' : 'Interface preview - native engine not attached.', isError: false });
  const [startup, setStartup] = useState({ visible: isHosted, progress: 0.08, slow: false });
  useEffect(() => {
    if (!startup.visible) {
      return;
    }

    const timer = window.setTimeout(() => {
      setStartup(current => current.visible && !current.slow ? { ...current, slow: true } : current);
    }, 10000);
    return () => window.clearTimeout(timer);
  }, [startup.visible]);
  const [alert, setAlert] = useState<StatusMessage | null>(null);
  const [toast, setToast] = useState<StatusMessage | null>(null);
  const [lyrics, setLyrics] = useState<LyricsState | null>(null);
  const [scoreNodeId, setScoreNodeId] = useState<string | null>(null);
  useEffect(() => {
    if (!toast) return;
    const timer = window.setTimeout(() => setToast(null), 4500);
    return () => window.clearTimeout(timer);
  }, [toast]);
  const [dismissedWarning, setDismissedWarning] = useState('');
  const [history, setHistory] = useState<HistorySnapshot>({ canUndo: false, canRedo: false, undoLabel: '', redoLabel: '' });
  const [sidebarWidth, setSidebarWidth] = useState(() => {
    const saved = Number(localStorage.getItem('ruse.sidebarWidth'));
    return saved >= 240 && saved <= 460 ? saved : 304;
  });
  const [sidebarCollapsed, setSidebarCollapsed] = useState(
    () => localStorage.getItem('ruse.sidebarCollapsed') === '1',
  );
  const [mixerOpen, setMixerOpen] = useState(() => localStorage.getItem('ruse.mixerOpen') === '1');
  const [explainer, setExplainer] = useState<ExplainerId | null>(null);
  const explainerUsage = useRef({ mixer: false, sidechain: false, vst3: false, native: false });
  const [timelineOpen, setTimelineOpen] = useState(false);
  useEffect(() => {
    activeSurfaceRef.current = timelineOpen ? 'timeline' : 'graph';
  }, [timelineOpen]);
  const [timelineIntroVisible, setTimelineIntroVisible] = useState(false);
  const dismissTimelineIntro = useCallback(() => setTimelineIntroVisible(false), []);
  const [timeline, setTimeline] = useState<TimelineState>({
    project: {
      version: 1,
      sampleRate: 48000,
      tempo: 120,
      timeSignatureNumerator: 4,
      timeSignatureDenominator: 4,
      loopStartSample: -1,
      loopEndSample: -1,
      markers: [],
      tracks: [],
    },
    playheadSample: 0,
    playing: false,
    sampleRate: 48000,
    canUndo: false,
    canRedo: false,
    recording: false,
    metronome: false,
    countInBeats: 4,
  });
  const [mixerWidth, setMixerWidth] = useState(() => {
    const saved = Number(localStorage.getItem('ruse.mixerWidth'));
    return saved >= 240 && saved <= 520 ? saved : 320;
  });
  const [showSettings, setShowSettings] = useState(false);
  const [settingsTab, setSettingsTab] = useState<SettingsTab>('behavior');
  const [showAudioHelp, setShowAudioHelp] = useState(false);
  const [showRouteCheck, setShowRouteCheck] = useState(false);
  const [showSupportReport, setShowSupportReport] = useState(false);
  const [storageChoice, setStorageChoice] = useState<{ kind: 'data' | 'models' | 'user'; path: string } | null>(null);
  const [processPicker, setProcessPicker] = useState<{ id: string; title: string; processId?: number; processName?: string } | null>(null);
  const [firstRouteOpen, setFirstRouteOpen] = useState(false);
  const [firstRouteResult, setFirstRouteResult] = useState<FirstRouteResult | null>(null);
  const [welcomeOpen, setWelcomeOpen] = useState(false);
  const [welcomeFirstRun, setWelcomeFirstRun] = useState(false);
  const [showClear, setShowClear] = useState(false);
  const [removeInvalidIds, setRemoveInvalidIds] = useState<string[] | null>(null);
  const [timelineTrackRemoval, setTimelineTrackRemoval] = useState<{ id: string; name: string } | null>(null);
  const [timelineTrackRename, setTimelineTrackRename] = useState<{ id: string; name: string } | null>(null);
  const [trayPrompt, setTrayPrompt] = useState(false);
  const [renamePrompt, setRenamePrompt] = useState<RenamePrompt | null>(null);
  const [canvasMenu, setCanvasMenu] = useState<CanvasMenu | null>(null);
  const [connectPicker, setConnectPicker] = useState<string | null>(null);
  const [chainEditor, setChainEditor] = useState<ChainEditorRequest | null>(null);
  const [renameLibrary, setRenameLibrary] = useState<CatalogItem | null>(null);
  const [libraryRemoval, setLibraryRemoval] = useState<CatalogItem | null>(null);
  const [aliases, setAliases] = useState<Record<string, string>>(() => {
    try {
      const parsed: unknown = JSON.parse(localStorage.getItem('ruse.libraryAliases') ?? '{}');
      if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return {};
      return Object.fromEntries(
        Object.entries(parsed as Record<string, unknown>)
          .filter((entry): entry is [string, string] => typeof entry[1] === 'string'));
    } catch {
      return {};
    }
  });
  const [frames, setFrames] = useState<FrameModel[]>([]);
  const [altPressed, setAltPressed] = useState(false);
  const [frameDraft, setFrameDraft] = useState<FrameModel | null>(null);
  const [frameRename, setFrameRename] = useState<FrameModel | null>(null);
  const [frameRemoval, setFrameRemoval] = useState<FrameRemoval | null>(null);
  const [recorderRemoval, setRecorderRemoval] = useState<RecorderRemoval | null>(null);
  const [frameTipDismissed, setFrameTipDismissed] = useState(() => localStorage.getItem('ruse.frameTipDismissed') === '1');
  const appShellRef = useRef<HTMLDivElement>(null);
  const activeSurfaceRef = useRef<'graph' | 'timeline'>('graph');
  const connectingRef = useRef(false);
  const draggingRef = useRef(false);
  const pendingTelemetry = useRef<TelemetrySnapshot | null>(null);
  const pendingParameterUpdates = useRef(new Map<string, {
    id: string; processor: number; parameter: number; value: number;
  }>());
  const pendingParameterFrame = useRef(0);
  const pendingMoves = useRef<Map<string, { x: number; y: number; at: number }>>(new Map());
  const flushPendingParameterUpdates = useCallback(() => {
    if (pendingParameterFrame.current) {
      cancelAnimationFrame(pendingParameterFrame.current);
      pendingParameterFrame.current = 0;
    }

    if (pendingParameterUpdates.current.size === 0) {
      return;
    }

    const updates = [...pendingParameterUpdates.current.values()];
    pendingParameterUpdates.current.clear();
    updateGraphNodes(current => applyParameterUpdates(current, updates));
  }, []);
  const framesRef = useRef<FrameModel[]>([]);
  const frameMoveCleanup = useRef<(() => void) | null>(null);
  const frameEditing = useRef(false);
  const [rejectedLinkId, setRejectedLinkId] = useState<string | null>(null);

  useEffect(() => {
    const resetInteraction = () => {
      if (!draggingRef.current && !connectingRef.current) return;
      draggingRef.current = false;
      connectingRef.current = false;
      appShellRef.current?.classList.remove('is-interacting');
      if (pendingTelemetry.current) {
        publishTelemetry(pendingTelemetry.current);
        pendingTelemetry.current = null;
      }
      flushPendingParameterUpdates();
    };

    const onVisibility = () => {
      if (document.visibilityState === 'hidden') resetInteraction();
    };

    window.addEventListener('blur', resetInteraction);
    window.addEventListener('pointerup', resetInteraction);
    window.addEventListener('pointercancel', resetInteraction);
    document.addEventListener('visibilitychange', onVisibility);
    return () => {
      window.removeEventListener('blur', resetInteraction);
      window.removeEventListener('pointerup', resetInteraction);
      window.removeEventListener('pointercancel', resetInteraction);
      document.removeEventListener('visibilitychange', onVisibility);
    };
  }, [flushPendingParameterUpdates]);

  const graphRef = useRef(graph);
  const settingsRef = useRef(settings);
  const sidebarCollapsedRef = useRef(sidebarCollapsed);
  const zCounter = useRef(1);
  useEffect(() => { graphRef.current = graph; }, [graph]);
  useEffect(() => {
    if (lyrics && !graph.nodes.some(node => node.id === lyrics.nodeId)) {
      setLyrics(null);
    }
  }, [graph.nodes, lyrics]);
  useEffect(() => {
    if (!scoreNodeId || graph.nodes.some(node => node.id === scoreNodeId)) return;
    send('score-close');
    setScoreNodeId(null);
    void loadScoreStore().then(store => {
      store.publishScore(null);
      store.publishScoreNotes([]);
    });
  }, [graph.nodes, scoreNodeId]);
  useEffect(() => { framesRef.current = frames; }, [frames]);
  useEffect(() => { settingsRef.current = settings; }, [settings]);
  useEffect(() => {
    setMotionMode(settings.motionMode ?? 'system');
  }, [settings.motionMode]);
  useEffect(() => () => frameMoveCleanup.current?.(), []);
  const reducedMotion = useReducedMotion();
  const applyDiagnostics = useCallback((show: boolean) => {
    const next = { ...settingsRef.current, showDiagnostics: show };
    settingsRef.current = next;
    setSettings(next);
    sendSettings(next);
  }, []);
  const toggleDiagnostics = useCallback(() => {
    applyDiagnostics(!settingsRef.current.showDiagnostics);
  }, [applyDiagnostics]);
  const closeMixer = useCallback(() => setMixerOpen(false), []);
  const openFirstRoute = useCallback(() => {
    setFirstRouteResult(null);
    setFirstRouteOpen(true);
  }, []);
  const openExplainer = useCallback((id: ExplainerId) => {
    localStorage.setItem(`ruse.explainer.${id}`, '1');
    setExplainer(id);
  }, []);
  const explainMixer = useCallback(() => openExplainer('mixer'), [openExplainer]);
  useEffect(() => {
    const onPickProcess = (event: Event) => setProcessPicker((event as CustomEvent).detail);
    window.addEventListener('ruse-pick-process', onPickProcess);
    return () => window.removeEventListener('ruse-pick-process', onPickProcess);
  }, []);
  useEffect(() => {
    const onOpenExplainer = (event: Event) => {
      const id = (event as CustomEvent).detail;
      if (id === 'mixer' || id === 'sidechain' || id === 'vst3' || id === 'native') openExplainer(id);
    };
    window.addEventListener('ruse-open-explainer', onOpenExplainer);
    return () => window.removeEventListener('ruse-open-explainer', onOpenExplainer);
  }, [openExplainer]);
  useEffect(() => {
    if (explainer || startup.visible || welcomeOpen) return;
    const current = {
      mixer: mixerOpen,
      sidechain: graph.nodes.some(node => node.supportsSidechain),
      vst3: graph.nodes.some(node => node.isVst3),
      native: graph.links.some(link => link.native === true),
    };
    const next = (Object.keys(current) as ExplainerId[]).find(id =>
      current[id] && !explainerUsage.current[id] &&
      localStorage.getItem(`ruse.explainer.${id}`) !== '1');
    explainerUsage.current = current;
    if (next) openExplainer(next);
  }, [explainer, graph.links, graph.nodes, mixerOpen, openExplainer, startup.visible, welcomeOpen]);
  useEffect(() => { sidebarCollapsedRef.current = sidebarCollapsed; }, [sidebarCollapsed]);
  useEffect(() => { localStorage.setItem('ruse.sidebarWidth', String(sidebarWidth)); }, [sidebarWidth]);
  useEffect(() => { localStorage.setItem('ruse.sidebarCollapsed', sidebarCollapsed ? '1' : '0'); }, [sidebarCollapsed]);
  useEffect(() => {
    if (!timelineOpen) {
      setTimelineIntroVisible(false);
      return;
    }

    if (localStorage.getItem('ruse.timelineIntroSeen') === '1') return;
    localStorage.setItem('ruse.timelineIntroSeen', '1');
    setTimelineIntroVisible(true);
  }, [timelineOpen]);

  useEffect(() => { localStorage.setItem('ruse.mixerOpen', mixerOpen ? '1' : '0'); }, [mixerOpen]);
  useEffect(() => {
    localStorage.setItem('ruse.mixerWidth', String(mixerWidth));
    workspaceRef.current?.style.setProperty('--mixer-width', `${mixerWidth}px`);
  }, [mixerWidth]);
  useLayoutEffect(() => {
    workspaceRef.current?.style.setProperty('--sidebar-width', `${sidebarWidth}px`);
  }, [sidebarWidth]);
  useEffect(() => { localStorage.setItem('ruse.libraryAliases', JSON.stringify(aliases)); }, [aliases]);

  useEffect(() => { localStorage.setItem('ruse.frameTipDismissed', frameTipDismissed ? '1' : '0'); }, [frameTipDismissed]);
  const saveFrames = (next: FrameModel[]) => {
    framesRef.current = next;
    setFrames(next);
    send('frames', { frames: next });
  };

  const snapFrameValue = (value: number) =>
    settingsRef.current.snapToGrid ? Math.round(value / 20) * 20 : Math.round(value);

  const nextFrameName = () => {
    const names = new Set(framesRef.current.map(frame => frame.name));
    let index = 1;
    while (names.has(`Group ${index}`)) index++;
    return `Group ${index}`;
  };

  const newFrameId = () => `frame-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;

  useEffect(() => {
    const down = (event: KeyboardEvent) => { if (event.key === 'Alt') setAltPressed(true); };
    const up = (event: KeyboardEvent) => { if (event.key === 'Alt') setAltPressed(false); };
    const blur = () => setAltPressed(false);
    window.addEventListener('keydown', down);
    window.addEventListener('keyup', up);
    window.addEventListener('blur', blur);
    return () => {
      window.removeEventListener('keydown', down);
      window.removeEventListener('keyup', up);
      window.removeEventListener('blur', blur);
    };
  }, []);

  useEffect(() => {
    const pane = graphElement.current?.querySelector<HTMLElement>('.react-flow__pane');
    if (!pane) return;
    let cleanup: (() => void) | undefined;

    const onDown = (event: PointerEvent) => {
      if (event.button !== 0 || (!event.ctrlKey && !event.metaKey)) return;
      const target = event.target as Element | null;
      if (target?.closest('.react-flow__node, .react-flow__edge, .ruse-frame')) return;

      event.preventDefault();
      event.stopPropagation();
      event.stopImmediatePropagation();

      const start = flow.screenToFlowPosition({ x: event.clientX, y: event.clientY });
      let rect: FrameModel = {
        id: '', name: '',
        x: snapFrameValue(start.x), y: snapFrameValue(start.y),
        width: 0, height: 0,
      };
      frameEditing.current = true;
      setFrameDraft(rect);

      let frame = 0;
      let pending: PointerEvent | null = null;
      const apply = () => {
        frame = 0;
        const moveEvent = pending;
        pending = null;
        if (!moveEvent) return;
        const point = flow.screenToFlowPosition({ x: moveEvent.clientX, y: moveEvent.clientY });
        const left = snapFrameValue(Math.min(start.x, point.x));
        const top = snapFrameValue(Math.min(start.y, point.y));
        const right = snapFrameValue(Math.max(start.x, point.x));
        const bottom = snapFrameValue(Math.max(start.y, point.y));
        rect = {
          id: '', name: '',
          x: left, y: top,
          width: Math.max(0, right - left), height: Math.max(0, bottom - top),
        };
        setFrameDraft(rect);
      };
      const move = (moveEvent: PointerEvent) => {
        pending = moveEvent;
        if (frame === 0) frame = requestAnimationFrame(apply);
      };

      const finish = () => {
        if (frame !== 0) {
          cancelAnimationFrame(frame);
          frame = 0;
        }
        apply();
        window.removeEventListener('pointermove', move);
        window.removeEventListener('pointerup', finish);
        window.removeEventListener('pointercancel', finish);
        cleanup = undefined;
        if (rect.width >= 60 && rect.height >= 40) {
          saveFrames([...framesRef.current, {
            ...rect,
            id: newFrameId(),
            name: nextFrameName(),
          }]);
        }
        setFrameDraft(null);
        frameEditing.current = false;
      };

      window.addEventListener('pointermove', move);
      window.addEventListener('pointerup', finish);
      window.addEventListener('pointercancel', finish);
      cleanup = () => {
        if (frame !== 0) {
          cancelAnimationFrame(frame);
          frame = 0;
        }
        window.removeEventListener('pointermove', move);
        window.removeEventListener('pointerup', finish);
        window.removeEventListener('pointercancel', finish);
        setFrameDraft(null);
        frameEditing.current = false;
      };
    };

    pane.addEventListener('pointerdown', onDown, true);
    return () => {
      pane.removeEventListener('pointerdown', onDown, true);
      cleanup?.();
    };
  }, [flow]);

  const resizeFrame = (event: React.PointerEvent<HTMLDivElement>, frame: FrameModel, handle: FrameHandle) => {
    if (!event.altKey) return;
    event.preventDefault();
    event.stopPropagation();
    const origin = { ...frame };
    frameEditing.current = true;
    let next = { ...frame };
    let frameRequest = 0;
    let pending: PointerEvent | null = null;

    const apply = () => {
      frameRequest = 0;
      const moveEvent = pending;
      pending = null;
      if (!moveEvent) return;
      const point = flow.screenToFlowPosition({ x: moveEvent.clientX, y: moveEvent.clientY });
      let left = origin.x;
      let top = origin.y;
      let right = origin.x + origin.width;
      let bottom = origin.y + origin.height;
      const x = snapFrameValue(point.x);
      const y = snapFrameValue(point.y);
      if (handle.includes('w')) left = Math.min(x, right - 60);
      if (handle.includes('e')) right = Math.max(x, left + 60);
      if (handle.includes('n')) top = Math.min(y, bottom - 40);
      if (handle.includes('s')) bottom = Math.max(y, top + 40);
      right = Math.max(left + 60, right);
      bottom = Math.max(top + 40, bottom);
      next = { ...origin, x: left, y: top, width: right - left, height: bottom - top };
      framesRef.current = framesRef.current.map(item => item.id === frame.id ? next : item);
      setFrames(framesRef.current);
    };

    const move = (moveEvent: PointerEvent) => {
      pending = moveEvent;
      if (frameRequest === 0) frameRequest = requestAnimationFrame(apply);
    };

    const finish = () => {
      if (frameRequest !== 0) {
        cancelAnimationFrame(frameRequest);
        frameRequest = 0;
      }
      apply();
      window.removeEventListener('pointermove', move);
      window.removeEventListener('pointerup', finish);
      window.removeEventListener('pointercancel', finish);
      saveFrames(framesRef.current);
      frameEditing.current = false;
    };

    window.addEventListener('pointermove', move);
    window.addEventListener('pointerup', finish);
    window.addEventListener('pointercancel', finish);
  };

  const moveFrame = (event: React.PointerEvent<HTMLDivElement>, frame: FrameModel) => {
    if (event.button !== 0 || event.altKey) return;
    const target = event.target as Element | null;
    if (target?.closest('button, input, select, textarea')) return;
    event.preventDefault();
    event.stopPropagation();
    frameMoveCleanup.current?.();
    frameEditing.current = true;
    draggingRef.current = true;
    setInteracting(true);

    const origin = { ...frame };
    const start = flow.screenToFlowPosition({ x: event.clientX, y: event.clientY });
    const movingNodes = getGraphNodes().filter(node => {
      const width = node.measured?.width ?? node.data.width ?? 204;
      const height = node.measured?.height ?? 140;
      const centerX = node.position.x + width / 2;
      const centerY = node.position.y + height / 2;
      return centerX >= origin.x && centerX <= origin.x + origin.width &&
        centerY >= origin.y && centerY <= origin.y + origin.height;
    });
    const origins = new Map(movingNodes.map(node => [node.id, { ...node.position }]));
    let next = origin;
    let moved = false;
    let frameRequest = 0;
    let pending: PointerEvent | null = null;

    const apply = () => {
      frameRequest = 0;
      const moveEvent = pending;
      pending = null;
      if (!moveEvent) return;
      const point = flow.screenToFlowPosition({ x: moveEvent.clientX, y: moveEvent.clientY });
      const x = snapFrameValue(origin.x + point.x - start.x);
      const y = snapFrameValue(origin.y + point.y - start.y);
      const dx = x - origin.x;
      const dy = y - origin.y;
      if (dx === 0 && dy === 0 && !moved) return;
      moved = true;
      next = { ...origin, x, y };
      framesRef.current = framesRef.current.map(item => item.id === frame.id ? next : item);
      setFrames(framesRef.current);
      if (origins.size > 0) {
        updateGraphNodes(current => current.map(node => {
          const from = origins.get(node.id);
          return from ? { ...node, position: { x: from.x + dx, y: from.y + dy } } : node;
        }));
      }
    };

    const move = (moveEvent: PointerEvent) => {
      pending = moveEvent;
      if (frameRequest === 0) frameRequest = requestAnimationFrame(apply);
    };

    const finish = () => {
      if (frameRequest !== 0) {
        cancelAnimationFrame(frameRequest);
        frameRequest = 0;
      }
      apply();
      window.removeEventListener('pointermove', move);
      window.removeEventListener('pointerup', finish);
      window.removeEventListener('pointercancel', finish);
      frameMoveCleanup.current = null;
      frameEditing.current = false;
      draggingRef.current = false;
      setInteracting(false);
      flushPendingTelemetry();
      if (!moved) return;
      saveFrames(framesRef.current);
      const dx = next.x - origin.x;
      const dy = next.y - origin.y;
      for (const node of movingNodes) {
        const from = origins.get(node.id);
        if (!from) continue;
        const x = from.x + dx;
        const y = from.y + dy;
        if (node.data.diagnostics) {
          saveDiagnosticsLayout({ ...loadDiagnosticsLayout(), x, y });
        } else {
          pendingMoves.current.set(node.id, { x, y, at: performance.now() });
          send('move', { id: node.id, x, y });
        }
      }
    };

    window.addEventListener('pointermove', move);
    window.addEventListener('pointerup', finish);
    window.addEventListener('pointercancel', finish);
    frameMoveCleanup.current = () => {
      if (frameRequest !== 0) {
        cancelAnimationFrame(frameRequest);
        frameRequest = 0;
      }
      window.removeEventListener('pointermove', move);
      window.removeEventListener('pointerup', finish);
      window.removeEventListener('pointercancel', finish);
    };
  };

  const removeFrameOnly = (frame: FrameModel) => {
    saveFrames(framesRef.current.filter(item => item.id !== frame.id));
  };

  const confirmRecorderRemoval = useCallback((ids: string[]): Promise<boolean> => {
    const active = getGraphNodes().filter(node =>
      ids.includes(node.id) &&
      node.data.isRecorder &&
      getNodeTelemetry(node.id)?.recordingStatus === 'REC');
    if (active.length === 0) return Promise.resolve(true);
    return new Promise(resolve => {
      setRecorderRemoval({
        id: active[0].id,
        title: active.map(node => node.data.title).join(', '),
        resolve,
      });
    });
  }, []);

  const requestClear = useCallback(async () => {
    const recorderIds = getGraphNodes()
      .filter(node => !node.data.diagnostics && node.data.isRecorder)
      .map(node => node.id);
    if (await confirmRecorderRemoval(recorderIds)) setShowClear(true);
  }, [confirmRecorderRemoval]);

  const requestRemoveInvalid = () => {
    const ids = getGraphNodes()
      .filter(node => !node.data.diagnostics && node.data.invalid)
      .map(node => node.id);
    if (ids.length > 0) setRemoveInvalidIds(ids);
  };

  const confirmRemoveInvalid = async () => {
    const ids = removeInvalidIds;
    setRemoveInvalidIds(null);
    if (!ids || ids.length === 0) return;
    if (!(await confirmRecorderRemoval(ids))) return;
    for (const id of ids) send('remove', { id });
    setShowRouteCheck(false);
  };

  const requestRemoveFrame = (frame: FrameModel) => {
    const nodeIds = getGraphNodes().filter(node => {
      if (node.data.diagnostics) return false;
      const width = node.measured?.width ?? 204;
      const height = node.measured?.height ?? 140;
      const x = node.position.x + width / 2;
      const y = node.position.y + height / 2;
      return x >= frame.x && x <= frame.x + frame.width && y >= frame.y && y <= frame.y + frame.height;
    }).map(node => node.id);
    if (nodeIds.length === 0) removeFrameOnly(frame);
    else setFrameRemoval({ frame, nodeIds });
  };
  useEffect(() => subscribe((type, payload) => {
    switch (type) {
      case 'catalog': if (isCatalogSnapshot(payload)) setCatalog(payload as CatalogSnapshot); break;
      case 'media-list': if (isMediaList(payload)) setMedia(payload as MediaListModel); break;
      case 'media-waveform': {
        if (isMediaWaveform(payload)) {
          const update = payload as { path: string; peaks: number[] };
          setMediaWaveforms(current => ({ ...current, [update.path]: update.peaks }));
        }
        break;
      }
      case 'graph':
        // A full snapshot supersedes any parameter deltas queued behind a drag.
        flushPendingParameterUpdates();
        if (isGraphSnapshot(payload)) setGraph(payload as GraphSnapshot);
        break;
      case 'node-state': {
        const update = payload as NodeStateUpdate;
        setGraph(current => applyNodeStateToGraph(current, update));
        updateGraphNodes(current => applyNodeStateToFlow(current, update));
        break;
      }
      case 'mixer-state': {
        const update = payload as MixerStateUpdate;
        setGraph(current => applyMixerStateToGraph(current, update));
        updateGraphNodes(current => applyMixerStateToFlow(current, update));
        break;
      }
      case 'mixer-input-state': {
        const update = payload as MixerInputStateUpdate;
        setGraph(current => applyMixerInputStateToGraph(current, update));
        updateGraphNodes(current => applyMixerInputStateToFlow(current, update));
        break;
      }
      case 'link-state': {
        const update = payload as LinkStateUpdate;
        setGraph(current => applyLinkState(current, update));
        break;
      }
      case 'link-reject': {
        const reject = payload as { id?: string; reason?: string };
        if (reject.id) {
          setRejectedLinkId(reject.id);
          window.setTimeout(() => {
            setRejectedLinkId(current => current === reject.id ? null : current);
          }, 900);
        }
        break;
      }
      case 'param': {
        const update = payload as { id: string; processor: number; parameter: number; value: number };
        pendingParameterUpdates.current.set(
          `${update.id}:${update.processor}:${update.parameter}`, update);
        // Keep node dragging and cable gestures free of parameter renders; the
        // queued changes flush as soon as the gesture ends.
        if (!draggingRef.current && !connectingRef.current &&
            !pendingParameterFrame.current) {
          pendingParameterFrame.current = requestAnimationFrame(() => {
            flushPendingParameterUpdates();
          });
        }
        break;
      }
      case 'source-state': {
        const update = payload as {
          id: string;
          toneFrequency?: number; toneWaveform?: string; toneLevelDb?: number;
          metronomeBpm?: number; metronomeBeatsPerBar?: number;
          synthFrequency?: number; synthWaveform?: string; synthLevelDb?: number;
          synthHarmonics?: number; synthDetuneCents?: number; synthNoise?: number;
          synthCutoffHz?: number; synthResonance?: number; synthMovement?: number;
          synthLfoRateHz?: number; synthStereoWidth?: number;
        };
        updateGraphNodes(current => applySourceState(current, update));
        break;
      }
      case 'timeline-bounce-progress': {
        const update = payload as { active?: boolean; progress?: number };
        setTimeline(current => ({ ...current, bouncing: update.active === true, bounceProgress: update.progress ?? 0 }));
        break;
      }
      case 'telemetry':
        if (!isTelemetrySnapshot(payload)) break;
        if (connectingRef.current || draggingRef.current) {
          pendingTelemetry.current = payload as TelemetrySnapshot;
        } else {
          publishTelemetry(payload as TelemetrySnapshot);
        }
        break;
      case 'settings':
        if (!isSettingsModel(payload)) break;
        setSettingsReady(true);
        setSettings(payload as SettingsModel);
        break;
      case 'storage-folder-chosen':
        setStorageChoice(payload as { kind: 'data' | 'models' | 'user'; path: string });
        break;
      case 'file-analysis': {
        const update = payload as { id: string; analysis?: FileAnalysis; error?: string };
        updateGraphNodes(current => current.map(node => node.id === update.id
          ? {
              ...node,
              data: {
                ...node.data,
                fileAnalysis: update.analysis ?? null,
                fileAnalysisError: update.error,
              },
            }
          : node));
        break;
      }
      case 'stem-progress': {
        const update = payload as {
          id: string;
          phase?: string;
          percent?: number;
          message?: string;
          modelInstalled?: boolean;
        };
        updateGraphNodes(current => current.map(node => node.id === update.id
          ? {
              ...node,
              data: {
                ...node.data,
                stemModelInstalled: update.modelInstalled ?? node.data.stemModelInstalled,
                stemPhase: update.phase ?? 'idle',
                stemProgress: update.percent ?? 0,
                stemError: update.phase === 'error' ? update.message : undefined,
              },
            }
          : node));
        break;
      }
      case 'first-route': setFirstRouteResult(payload as FirstRouteResult); break;
      case 'tray-open-mixer': setMixerOpen(true); break;
      case 'tray-open-timeline': setTimelineOpen(true); break;
      case 'timeline': {
        if (!isTimelineState(payload)) break;
        const incoming = payload as TimelineState;
        resetTimelinePlayhead(incoming.playheadSample ?? 0);
        setTimeline(current => {
          const peaks = new Map(current.project.tracks.flatMap(track =>
            track.clips.map(clip => [clip.id, clip.peaks] as const)));
          const tracks = incoming.project.tracks.map(track => ({
            ...track,
            clips: track.clips.map(clip => ({
              ...clip,
              peaks: clip.peaks?.length ? clip.peaks : peaks.get(clip.id) ?? [],
            })),
          }));
          return { ...incoming, project: { ...incoming.project, tracks } };
        });
        break;
      }
      case 'timeline-track': {
        const update = payload as {
          trackId: string;
          gain: number;
          muted: boolean;
          solo: boolean;
          canUndo?: boolean;
          canRedo?: boolean;
        };
        setTimeline(current => {
          const index = current.project.tracks.findIndex(track => track.id === update.trackId);
          if (index < 0) return current;
          const track = current.project.tracks[index];
          const canUndo = update.canUndo ?? current.canUndo;
          const canRedo = update.canRedo ?? current.canRedo;
          if (track.gain === update.gain && track.muted === update.muted &&
              track.solo === update.solo && current.canUndo === canUndo &&
              current.canRedo === canRedo) {
            return current;
          }

          const tracks = current.project.tracks.slice();
          tracks[index] = {
            ...track,
            gain: update.gain,
            muted: update.muted,
            solo: update.solo,
          };
          return {
            ...current,
            canUndo,
            canRedo,
            project: { ...current.project, tracks },
          };
        });
        break;
      }
      case 'timeline-playhead': {
        const update = payload as { playheadSample: number; playing: boolean };
        publishTimelinePlayhead(update.playheadSample);
        setTimeline(current => current.playing === update.playing
          ? current
          : { ...current, playing: update.playing });
        break;
      }
      case 'history': setHistory(payload as HistorySnapshot); break;
      case 'chain-edit': send('effect-catalog-parameters'); setChainEditor(payload as ChainEditorRequest); break;
      case 'status': setStatus(payload as StatusMessage); break;
      case 'alert': setAlert(payload as StatusMessage); break;
      case 'toast': setToast(payload as StatusMessage); break;
      case 'splash': {
        const detail = payload as { firstRun?: boolean } | null;
        setWelcomeFirstRun(Boolean(detail?.firstRun));
        setWelcomeOpen(true);
        break;
      }
      case 'welcome':
        setWelcomeFirstRun(false);
        setWelcomeOpen(true);
        break;
      case 'lyrics-result': {
        const next = payload as LyricsState | null;
        if (!next || typeof next.nodeId !== 'string') break;
        if (!Array.isArray(next.lines)) next.lines = [];
        setLyrics(next.status === 'cleared' ? null : next);
        break;
      }
      case 'score-state': {
        const next = payload as ScoreState | null;
        if (!next || typeof next.nodeId !== 'string') break;
        void loadScoreStore().then(store => {
          if (next.status === 'preparing') store.publishScoreNotes([]);
          store.publishScore(next);
        });
        setScoreNodeId(current => current === next.nodeId ? current : next.nodeId);
        break;
      }
      case 'score-notes': {
        const next = payload as { nodeId?: string; notes?: ScoreNote[] } | null;
        if (!next || typeof next.nodeId !== 'string') break;
        const notes = Array.isArray(next.notes) ? next.notes : [];
        void loadScoreStore().then(store => store.publishScoreNotes(notes));
        break;
      }
      case 'startup-progress': {
        const detail = payload as { progress?: number };
        const progress = Number.isFinite(detail.progress) ? Math.max(0.05, Math.min(1, detail.progress!)) : 0.1;
        setStartup(current => ({ ...current, visible: true, progress }));
        break;
      }
      case 'startup-complete':
        setStartup(current => ({ ...current, progress: 1 }));
        window.setTimeout(() => setStartup(current => ({ ...current, visible: false })), 250);
        break;
      case 'close-to-tray': setTrayPrompt(true); break;
    }
  }), []);

  useEffect(() => () => {
    if (pendingParameterFrame.current) {
      cancelAnimationFrame(pendingParameterFrame.current);
      pendingParameterFrame.current = 0;
    }
  }, []);

  useEffect(() => {
    send('ready');
    if (!isHosted) {
      publishTelemetry(createDemoTelemetry(0));
      const timer = window.setInterval(() => publishTelemetry(createDemoTelemetry(performance.now())), 100);
      return () => window.clearInterval(timer);
    }
    return undefined;
  }, []);

  useEffect(() => {
    const openSettings = (event: Event) => {
      const detail = (event as CustomEvent<{ tab?: SettingsTab  }>).detail;
      setSettingsTab(detail?.tab ?? 'behavior');
      setShowSettings(true);
    };
    window.addEventListener('ruse-open-settings', openSettings);
    return () => window.removeEventListener('ruse-open-settings', openSettings);
  }, []);

  useEffect(() => {
    const renameNode = (event: Event) => {
      const detail = (event as CustomEvent<{ id?: string; title?: string; chain?: boolean  }>).detail;
      if (!detail?.id) return;
      if (detail.chain) send('chain-open', { id: detail.id });
      else setRenamePrompt({ id: detail.id, title: detail.title ?? '' });
    };
    window.addEventListener('ruse-rename-node', renameNode);
    return () => window.removeEventListener('ruse-rename-node', renameNode);
  }, []);

  useEffect(() => {
    const removeRecorder = (event: Event) => {
      const detail = (event as CustomEvent<RecorderRemoval>).detail;
      if (detail?.id) setRecorderRemoval(detail);
    };
    window.addEventListener('ruse-remove-recorder', removeRecorder);
    return () => window.removeEventListener('ruse-remove-recorder', removeRecorder);
  }, []);

  useEffect(() => {
    const closeDiagnostics = () => applyDiagnostics(false);
    window.addEventListener('ruse-close-diagnostics', closeDiagnostics);
    return () => window.removeEventListener('ruse-close-diagnostics', closeDiagnostics);
  }, [applyDiagnostics]);

  useEffect(() => {
    const titles: Record<string, string> = {};
    for (const node of graph.nodes) {
      titles[node.id] = node.isRecorder ? 'Record to file' : node.title;
    }
    setNodeTitles(titles);
  }, [graph.version]);

  const sendAdd = useCallback((item: CatalogItem, position: { x: number; y: number }, linkId?: string, connectTo?: string) => {
    send('add', {
      kind: item.kind,
      id: item.id,
      title: aliases[catalogKey(item)]?.trim() || t(item.name),
      processId: item.processId ?? 0,
      micHint: item.micHint ?? '',
      filePath: item.filePath ?? '',
      linkId: linkId ?? '',
      x: Math.round(position.x / 20) * 20,
      y: Math.round(position.y / 20) * 20,
      connectTo: connectTo ?? '',
    });
  }, [aliases, t]);

  const findLinkAtPoint = (point: { x: number; y: number }): string | undefined => {
    const threshold = Math.max(10, 18 / Math.max(0.25, flow.getViewport().zoom));
    let closest: string | undefined;
    let closestDistance = threshold;

    document.querySelectorAll<SVGGElement>('.react-flow__edge').forEach(edge => {
      const id = edge.getAttribute('data-id');
      const path = edge.querySelector<SVGPathElement>('.react-flow__edge-path');
      if (!id || !path) return;
      try {
        const length = path.getTotalLength();
        if (!Number.isFinite(length) || length <= 0) return;
        const samples = Math.max(24, Math.min(120, Math.ceil(length / 8)));
        for (let index = 0; index <= samples; index++) {
          const sample = path.getPointAtLength(length * index / samples);
          const distance = Math.hypot(sample.x - point.x, sample.y - point.y);
          if (distance < closestDistance) {
            closestDistance = distance;
            closest = id;
          }
        }
      } catch {
        // A path can disappear between the drop and the query during teardown.
      }
    });

    return closest;
  };

  const focusMixerNode = useCallback((id: string) => {
    const target = getGraphNodes().find(node => node.id === id);
    if (!target) return;

    const currentTop = getGraphNodes().reduce((top, node) => Math.max(top, node.zIndex ?? 0), 0);
    zCounter.current = Math.max(zCounter.current, currentTop) + 1;
    const zIndex = zCounter.current;
    updateGraphNodes(current => current.map(node => {
      if (node.id === id) return { ...node, zIndex, selected: true };
      return node.selected ? { ...node, selected: false } : node;
    }));

    const width = target.measured?.width ?? 204;
    const height = target.measured?.height ?? 140;
    flow.setCenter(target.position.x + width / 2, target.position.y + height / 2, {
      zoom: flow.getZoom(),
      duration: reducedMotion ? 0 : 220,
    });
  }, [flow, reducedMotion]);

  const findFreeSpot = useCallback((position: { x: number; y: number }, width = 204, height = 140) => {
    const others = getGraphNodes().map(node => ({
      id: node.id,
      x: node.position.x,
      y: node.position.y,
      width: node.measured?.width ?? 204,
      height: node.measured?.height ?? 140,
    }));
    return nearestFreePosition({ id: 'new', x: position.x, y: position.y, width, height }, others);
  }, []);

  const quickAdd = useCallback((item: CatalogItem) => {
    const bounds = graphElement.current?.getBoundingClientRect();
    const count = getGraphNodes().length;
    const position = bounds
      ? flow.screenToFlowPosition({ x: bounds.left + bounds.width / 2, y: bounds.top + bounds.height / 2 })
      : { x: 60 + count * 30, y: 60 + count * 30 };
    if (item.kind === 'template') {
      send('insert-template', {
        id: item.id,
        x: Math.round((position.x - 180) / 20) * 20,
        y: Math.round((position.y - 120) / 20) * 20,
      });
      return;
    }

    const width = item.kind === 'vst3' ? 340 : 204;
    sendAdd(item, findFreeSpot({ x: position.x - width / 2, y: position.y - 60 }, width));
  }, [flow, sendAdd, findFreeSpot]);

  const newChain = useCallback(
    () => {
      send('effect-catalog-parameters');
      setChainEditor({ name: 'My chain', elements: [] });
    }, []);
  const rescanPlugins = useCallback(() => send('vst3-rescan'), []);
  const ensurePlugins = useCallback(() => send('vst3-scan-if-needed'), []);
  const warmCatalogPanels = useCallback(() => send('warm-catalog-panels'), []);
  const editChain = useCallback((item: CatalogItem) => {
    send('effect-catalog-parameters');
    setChainEditor({
      name: item.name,
      previousName: item.name,
      elements: (item.elements ?? []).map(element => ({ typeId: element.typeId, parameters: { ...element.parameters } })),
    });
  }, []);

  const tidyGraph = useCallback(() => {
    const layoutNodes = getGraphNodes()
      .filter(node => !node.data.diagnostics)
      .map(node => ({
        id: node.id,
        kind: node.data.kind,
        width: node.measured?.width ?? node.data.width ?? 204,
        height: node.measured?.height ?? node.data.height ?? 140,
        x: node.position.x,
        y: node.position.y,
      }));
    const positions = tidyGraphLayout(
      layoutNodes,
      graphRef.current.links.map(link => ({ from: link.from, to: link.to, kind: link.kind })),
      framesRef.current,
    );

    if (positions.length > 0) {
      const byId = new Map(positions.map(position => [position.id, position]));
      updateGraphNodes(current => current.map(node => {
        const position = byId.get(node.id);
        return position ? { ...node, position: { x: position.x, y: position.y } } : node;
      }));
      send('move-many', { positions });
    }
    setCanvasMenu(null);
  }, []);


  const openTimeline = useCallback(() => {
    setTimelineOpen(true);
    send('timeline-open');
  }, [send]);

  const closeTimeline = useCallback(() => {
    send('timeline-stop');
    setTimelineOpen(false);
  }, [send]);

  const toggleTimeline = useCallback(() => {
    if (timelineOpen) {
      closeTimeline();
      return;
    }

    openTimeline();
  }, [closeTimeline, openTimeline, timelineOpen]);


  const duplicateSelected = () => {
    const selected = getGraphNodes().find(node => node.selected && !node.data.diagnostics);
    if (selected) send('duplicate', { id: selected.id });
  };

  const muteSelected = () => {
    const selected = getGraphNodes().find(node => node.selected && !node.data.diagnostics);
    if (selected) send('mute', { id: selected.id, value: !selected.data.muted });
  };

  const setInteracting = (value: boolean) => {
    appShellRef.current?.classList.toggle('is-interacting', value);
  };

  const flushPendingTelemetry = () => {
    if (pendingTelemetry.current) {
      publishTelemetry(pendingTelemetry.current);
      pendingTelemetry.current = null;
    }
    flushPendingParameterUpdates();
  };

  const fitGraph = () => flow.fitView({ padding: 0.18, duration: reducedMotion ? 0 : 180 });
  const modalOpen = showSettings || showAudioHelp || welcomeOpen || firstRouteOpen || showRouteCheck || processPicker != null || explainer != null ||
    timelineIntroVisible || showClear || removeInvalidIds != null || showSupportReport || trayPrompt || renamePrompt != null || chainEditor != null ||
    renameLibrary != null || libraryRemoval != null || canvasMenu != null;

  useEffect(() => {
    if (!canvasMenu) return;
    document.querySelector<HTMLElement>('.context-menu [role="menuitem"]')?.focus();
  }, [canvasMenu]);

  const onContextMenuKeyDown = (event: React.KeyboardEvent<HTMLDivElement>) => {
    const items = Array.from(
      event.currentTarget.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'));
    if (items.length === 0) return;
    if (event.key === 'Escape') {
      event.preventDefault();
      setCanvasMenu(null);
      return;
    }

    const current = items.indexOf(document.activeElement as HTMLButtonElement);
    let next = current;
    if (event.key === 'ArrowDown') next = current < 0 ? 0 : (current + 1) % items.length;
    else if (event.key === 'ArrowUp') next = current < 0 ? items.length - 1 : (current - 1 + items.length) % items.length;
    else if (event.key === 'Home') next = 0;
    else if (event.key === 'End') next = items.length - 1;
    else return;
    event.preventDefault();
    items[next].focus();
  };

  useEffect(() => {
    const handler = (event: KeyboardEvent) => {
      if (event.defaultPrevented) return;
      if (modalOpen || hasOpenDialog()) return;

      const target = event.target as HTMLElement;
      const textInput = target instanceof HTMLInputElement &&
        !['range', 'checkbox', 'radio', 'button', 'submit'].includes(target.type);
      const editing = textInput || target.tagName === 'TEXTAREA' || target.tagName === 'SELECT' || target.isContentEditable;
      if (event.key === 'F1') {
        event.preventDefault();
        setSettingsTab('diagnostics');
        setShowSettings(true);
        return;
      }
      if (event.key === 'F5') {
        event.preventDefault();
        send('refresh');
        return;
      }
      if (editing) return;

      // Space is the global timeline transport, like a DAW. Text fields keep
      // their space, and checkboxes/switches keep their own toggle.
      if ((event.key === ' ' || event.code === 'Space') &&
          !hasOpenMenu() &&
          !event.ctrlKey && !event.metaKey && !event.altKey &&
          !isSpaceOwnedByControl(target) &&
          (!isInteractiveTarget(target) || isTimelineTransportTarget(target))) {
        event.preventDefault();
        event.stopPropagation();
        if (event.repeat) return;
        if (!timelineOpen) {
          setTimelineOpen(true);
          send('timeline-open');
        }
        send('timeline-toggle');
        return;
      }

      if (shouldIgnoreShortcut(event, false)) return;
      const modifier = event.ctrlKey || event.metaKey;
      const timelineHistory = timelineOpen && activeSurfaceRef.current === 'timeline';
      if (modifier && event.key.toLowerCase() === 'z') {
        event.preventDefault();
        send(timelineHistory
          ? (event.shiftKey ? 'timeline-redo' : 'timeline-undo')
          : (event.shiftKey ? 'redo' : 'undo'));
      } else if (modifier && event.key.toLowerCase() === 'y') {
        event.preventDefault();
        send(timelineHistory ? 'timeline-redo' : 'redo');
      } else if (modifier && event.shiftKey && event.key.toLowerCase() === 'd') {
        event.preventDefault();
        toggleDiagnostics();
      } else if (modifier && event.shiftKey && event.key.toLowerCase() === 'm') {
        event.preventDefault();
        send('mic-mute', { value: !ui.micMuted });
      } else if (modifier && event.key === ',') {
        event.preventDefault();
        setSettingsTab('behavior');
        setShowSettings(true);
      } else if (modifier && event.key.toLowerCase() === 'd') {
        event.preventDefault();
        duplicateSelected();
      } else if (modifier && event.key.toLowerCase() === 'f') {
        event.preventDefault();
        if (sidebarCollapsedRef.current) {
          setSidebarCollapsed(false);
          window.setTimeout(() => window.dispatchEvent(new CustomEvent('ruse-focus-search')), 60);
        } else {
          window.dispatchEvent(new CustomEvent('ruse-focus-search'));
        }
      } else if (modifier && event.key.toLowerCase() === 'l') {
        event.preventDefault();
        setSidebarCollapsed(value => !value);
      } else if (modifier && event.key.toLowerCase() === 'm') {
        event.preventDefault();
        setMixerOpen(value => !value);
      } else if (modifier && event.key.toLowerCase() === 't') {
        event.preventDefault();
        toggleTimeline();
      } else if (modifier && !event.shiftKey && event.key.toLowerCase() === 'r') {
        event.preventDefault();
        send('transport', { running: !running });
      } else if (modifier && event.key.toLowerCase() === 's') {
        event.preventDefault();
        send('save-preset');
      } else if (modifier && event.key.toLowerCase() === 'o') {
        event.preventDefault();
        send('load-preset');
      } else if (modifier && ['1', '2', '3', '4', '5'].includes(event.key)) {
        event.preventDefault();
        const sections: Record<string, string> = {
          '1': 'Applications',
          '2': 'Speakers & headphones',
          '3': 'Microphones & inputs',
          '4': 'Virtual outputs',
          '5': 'Effects',
        };
        window.dispatchEvent(new CustomEvent('ruse-focus-section', { detail: { label: sections[event.key] } }));
      } else if (event.key === '?' || (event.key === '/' && event.shiftKey)) {
        event.preventDefault();
        setSettingsTab('diagnostics');
        setShowSettings(true);
      } else if (event.key.toLowerCase() === 'b') {
        if (activeSurfaceRef.current !== 'graph') return;
        const selected = getGraphNodes().find(node =>
          node.selected && node.data.kind === 'modifier' && !node.data.diagnostics);
        if (selected) {
          send('effect-enabled', { id: selected.id, value: selected.data.enabled === false });
        }
      } else if (event.key.toLowerCase() === 'f') {
        if (activeSurfaceRef.current !== 'graph') return;
        fitGraph();
      } else if (event.key.toLowerCase() === 'm') {
        if (activeSurfaceRef.current !== 'graph') return;
        muteSelected();
      } else if (event.key.toLowerCase() === 't') {
        if (activeSurfaceRef.current !== 'graph') return;
        tidyGraph();
      } else if (event.key === '0') {
        if (activeSurfaceRef.current !== 'graph') return;
        flow.zoomTo(1, { duration: reducedMotion ? 0 : 160 });
      } else if (event.key === '+' || event.key === '=') {
        if (activeSurfaceRef.current !== 'graph') return;
        flow.zoomIn({ duration: reducedMotion ? 0 : 120 });
      } else if (event.key === '-') {
        if (activeSurfaceRef.current !== 'graph') return;
        flow.zoomOut({ duration: reducedMotion ? 0 : 120 });
      } else if (event.key === 'Escape') {
        setCanvasMenu(null);
      }
    };
    window.addEventListener('keydown', handler);
    return () => window.removeEventListener('keydown', handler);
  }, [flow, reducedMotion, toggleDiagnostics, modalOpen, running, ui.micMuted, timelineOpen, toggleTimeline]);

  const startSidebarResize = (event: React.PointerEvent<HTMLDivElement>) => {
    event.preventDefault();
    const startX = event.clientX;
    const startWidth = sidebarWidth;
    let nextWidth = startWidth;
    document.body.classList.add('sidebar-resizing');

    // Move the grid track directly instead of re-rendering the whole app on
    // every pointer sample; the graph stays smooth while the library resizes.
    const move = (moveEvent: PointerEvent) => {
      nextWidth = Math.min(460, Math.max(240, startWidth + moveEvent.clientX - startX));
      workspaceRef.current?.style.setProperty('--sidebar-width', `${nextWidth}px`);
    };

    const finish = () => {
      window.removeEventListener('pointermove', move);
      window.removeEventListener('pointerup', finish);
      window.removeEventListener('pointercancel', finish);
      document.body.classList.remove('sidebar-resizing');
      setSidebarWidth(nextWidth);
    };

    window.addEventListener('pointermove', move);
    window.addEventListener('pointerup', finish);
    window.addEventListener('pointercancel', finish);
  };

  const startMixerResize = useCallback((event: React.PointerEvent<HTMLDivElement>) => {
    event.preventDefault();
    const startX = event.clientX;
    const startWidth = mixerWidth;
    let nextWidth = startWidth;
    document.body.classList.add('mixer-resizing');
    const move = (moveEvent: PointerEvent) => {
      nextWidth = Math.min(520, Math.max(240, startWidth - (moveEvent.clientX - startX)));
      workspaceRef.current?.style.setProperty('--mixer-width', `${nextWidth}px`);
    };
    const finish = () => {
      window.removeEventListener('pointermove', move);
      window.removeEventListener('pointerup', finish);
      window.removeEventListener('pointercancel', finish);
      document.body.classList.remove('mixer-resizing');
      setMixerWidth(nextWidth);
    };
    window.addEventListener('pointermove', move);
    window.addEventListener('pointerup', finish);
    window.addEventListener('pointercancel', finish);
  }, [mixerWidth]);

  const graphNodeCount = graph.nodes.length;
  const graphOutputs = useMemo<CatalogItem[]>(() => {
    const seen = new Set<string>();
    return graph.nodes
      .filter(node =>
        node.kind === 'output' &&
        node.isRecorder !== true &&
        node.isNetworkOutput !== true &&
        Boolean(node.deviceId))
      .map(node => ({
        id: node.deviceId!,
        kind: 'output' as const,
        name: node.title,
        subtitle: node.subtitle,
        details: '',
      }))
      .filter(output => {
        if (seen.has(output.id)) return false;
        seen.add(output.id);
        return true;
      });
  }, [graph.nodes]);
  const audioPlaying = catalog.apps.some(item => item.active === true);
  const audibleSourceSignature = useMemo(() => {
    const activeApps = catalog.apps.filter(app => app.active === true);
    return graph.nodes
      .filter(node => {
        if (node.kind !== 'source' || node.muted) return false;
        if (node.flavor === 'system') return activeApps.length > 0;
        if (node.flavor !== 'app') return false;
        return activeApps.some(app =>
          (node.processId != null && app.processId === node.processId) ||
          (!!node.processName && !!app.processName &&
            app.processName.toLowerCase() === node.processName.toLowerCase()));
      })
      .map(node => node.id)
      .sort()
      .join('|');
  }, [catalog.apps, graph.nodes]);

  const audibleSourceSignatureRef = useRef('');
  useEffect(() => {
    if (audibleSourceSignatureRef.current === audibleSourceSignature) return;
    audibleSourceSignatureRef.current = audibleSourceSignature;
    if (audibleSourceSignature && !running) {
      send('transport', { running: true });
    }
  }, [audibleSourceSignature, running]);

  const primaryWarning = graph.warnings?.find(warning => warning.severity === 'warning') ?? graph.warnings?.[0];
  const warningSignature = primaryWarning
    ? `${primaryWarning.severity}|${primaryWarning.sourceId}|${primaryWarning.outputId}|${primaryWarning.deviceName}|${primaryWarning.message}`
    : '';
  useEffect(() => {
    if (!warningSignature) setDismissedWarning('');
  }, [warningSignature]);
  const warningVisible = !!primaryWarning && warningSignature !== dismissedWarning;
  const deviceSignature = useMemo(
    () => graph.nodes.map(node => `${node.id}:${node.deviceId ?? ''}`).join('|'),
    [graph.nodes],
  );
  const nodeStructureSignature = useMemo(
    () => graph.nodes.map(node =>
      `${node.id}:${node.kind}:${node.title}:${node.enabled === false}:${node.isMetronome === true}:${node.isToneGenerator === true}:${node.isSynthGenerator === true}:${node.parameters.map(parameter => `${parameter.processorIndex}.${parameter.parameterIndex}`).join(',')}`).join('|'),
    [graph.nodes],
  );
  const linkStructureSignature = useMemo(
    () => graph.links.map(link => `${link.id}:${link.from}:${link.to}:${link.kind}:${link.enabled !== false}`).join('|'),
    [graph.links],
  );
  const usedDeviceIds = useMemo(
    () => new Set(graph.nodes.filter(node => node.deviceId).map(node => node.deviceId!)),
    [deviceSignature],
  );
  const mixerSources = useMemo(
    () => mixerOpen ? graph.nodes.filter(node => node.kind === 'source') : EMPTY_NODES,
    [graph.nodes, mixerOpen],
  );
  const mixerOutputs = useMemo(
    () => mixerOpen ? graph.nodes.filter(node => node.kind === 'output') : EMPTY_NODES,
    [graph.nodes, mixerOpen],
  );
  const mixerModifiers = useMemo(
    () => mixerOpen ? graph.nodes.filter(node => node.kind === 'modifier') : EMPTY_NODES,
    [graph.nodes, mixerOpen],
  );
  const timelineNodeIds = useMemo(
    () => new Set(graph.nodes.map(node => node.id)),
    [nodeStructureSignature],
  );
  const timelineAutomationTargets = useMemo<TimelineAutomationTarget[]>(() => {
    if (!timelineOpen) return [];
    const nodesById = new Map(graph.nodes.map(node => [node.id, node]));
    const downstream = new Map<string, string[]>();
    for (const link of graph.links) {
      if (link.kind !== 'source-modifier' && link.kind !== 'modifier-modifier') continue;
      const list = downstream.get(link.from);
      if (list) list.push(link.to);
      else downstream.set(link.from, [link.to]);
    }

    const reachableByTrack = new Map<string, Set<string>>();
    const reachCount = new Map<string, number>();
    for (const track of timeline.project.tracks) {
      const start = track.sourceNodeId ?? track.generatorNodeId;
      const reachable = new Set<string>();
      if (start) {
        const pending = [start];
        for (let index = 0; index < pending.length; index++) {
          const id = pending[index];
          if (reachable.has(id)) continue;
          reachable.add(id);
          for (const next of downstream.get(id) ?? []) {
            if (!reachable.has(next)) pending.push(next);
          }
        }
      }

      reachableByTrack.set(track.id, reachable);
      for (const id of reachable) {
        reachCount.set(id, (reachCount.get(id) ?? 0) + 1);
      }
    }

    const targets: TimelineAutomationTarget[] = [];
    for (const track of timeline.project.tracks) {
      for (const id of reachableByTrack.get(track.id) ?? []) {
        const node = nodesById.get(id);
        if (!node || !(node.kind === 'modifier' ||
          node.isMetronome || node.isToneGenerator || node.isSynthGenerator)) {
          continue;
        }

        const section = (reachCount.get(id) ?? 0) > 1 ? 'shared' : 'track';
        for (const parameter of node.parameters) {
          targets.push({
            nodeId: node.id,
            trackId: track.id,
            section,
            label: `${node.title} · ${parameter.name}`,
            processorIndex: parameter.processorIndex,
            parameterIndex: parameter.parameterIndex,
            min: parameter.min,
            max: parameter.max,
            value: parameter.value,
          });
        }
      }

      if (!track.generatorNodeId) {
        for (const clip of track.clips.filter(clip => Boolean(clip.sourcePath))) {
          targets.push({
            nodeId: `clip:${clip.id}`,
            trackId: track.id,
            section: 'track',
            label: `${track.name} · ${clip.name || t('Audio clip')} · ${t('Clip pitch')}`,
            processorIndex: -1,
            parameterIndex: 0,
            min: -24,
            max: 24,
            value: clip.pitchSemitones ?? 0,
          });
        }
      }
    }

    return targets;
  }, [linkStructureSignature, nodeStructureSignature, timeline.project.tracks, timelineOpen, t]);
  const menuNode = canvasMenu?.kind === 'node' ? canvasMenu.node : undefined;
  const menuLink = canvasMenu?.kind === 'edge' ? graph.links.find(link => link.id === canvasMenu.id) : undefined;
  const connectFrom = connectPicker ? graph.nodes.find(node => node.id === connectPicker) : undefined;
  const connectCandidates = connectFrom
    ? graph.nodes.filter(candidate => {
        if (candidate.id === connectFrom.id) return false;
        const direction = audioLinkDirection(connectFrom, candidate);
        if (!direction) return false;
        return !graph.links.some(link =>
          link.from === direction.from && link.to === direction.to);
      })
    : [];
  const menuDbVertical = menuNode?.isDbMeter
    ? (getNodeTelemetry(menuNode.id)?.dbMeterVertical ?? true)
    : true;
  const menuLeft = canvasMenu ? Math.min(canvasMenu.x, window.innerWidth - 230) : 0;
  const menuTop = canvasMenu ? Math.min(canvasMenu.y, window.innerHeight - 300) : 0;

  const toolbarTransport = useCallback((value: boolean) => send('transport', { running: value }), []);
  const toolbarRefresh = useCallback(() => send('refresh'), []);
  const toolbarSave = useCallback(() => send('save-preset'), []);
  const toolbarLoad = useCallback(() => send('load-preset'), []);
  const toolbarUndo = useCallback(() => send('undo'), []);
  const toolbarRedo = useCallback(() => send('redo'), []);
  const toolbarMicMute = useCallback(
    () => send('mic-mute', { value: !ui.micMuted }), [ui.micMuted]);
  const toolbarSettings = useCallback(() => {
    setSettingsTab('behavior');
    setShowSettings(true);
  }, []);
  const toolbarMixer = useCallback(() => setMixerOpen(value => !value), []);
  const toolbarCheckRoute = useCallback(() => setShowRouteCheck(true), []);
  const settingsOutputs = useMemo(
    () => [...catalog.outputs, ...catalog.virtuals],
    [catalog.outputs, catalog.virtuals],
  );
  const settingsVirtualInputs = useMemo(
    () => catalog.inputs.filter(item => item.virtual),
    [catalog.inputs],
  );
  const settingsChange = useCallback((next: SettingsModel) => {
    setSettings(next);
    sendSettings(next);
  }, []);
  const closeSettings = useCallback(() => setShowSettings(false), []);
  const openSupportReport = useCallback(() => {
    setShowSettings(false);
    setShowSupportReport(true);
  }, []);

  return (
    <I18nProvider language={activeLanguage }>
    <div
      ref={appShellRef}
      className={`app-shell ${settings.signalGlow ? 'signal-glow' : ''} ${settings.connectorAnimation ? 'connector-animation' : ''} ${settings.highlightCableOnHover ? 'cable-hover' : ''} ${settings.cableAnimation ? 'cable-animation' : ''} ${settings.canvasShadows ? '' : 'no-canvas-shadows'} ${settings.cableGlow ? '' : 'no-cable-glow'} ${altPressed ? 'alt' : ''}`}
      onPointerDownCapture={event => {
        const target = event.target as Element | null;
        if (target?.closest('.timeline-dock')) activeSurfaceRef.current = 'timeline';
        else if (target?.closest('.react-flow')) activeSurfaceRef.current = 'graph';
      }}
      onFocusCapture={event => {
        const target = event.target as Element | null;
        if (target?.closest('.timeline-dock')) activeSurfaceRef.current = 'timeline';
        else if (target?.closest('.react-flow')) activeSurfaceRef.current = 'graph';
      }}
    >
      <TitleBar version={settings.appVersion} />
      <Toolbar
        running={running}
        audioPlaying={audioPlaying}
        micMuted={ui.micMuted}
        canUndo={history.canUndo}
        canRedo={history.canRedo}
        undoLabel={history.undoLabel}
        redoLabel={history.redoLabel}
        onTransport={toolbarTransport}
        onRefresh={toolbarRefresh}
        onSave={toolbarSave}
        onLoad={toolbarLoad}
        onClear={requestClear}
        onUndo={toolbarUndo}
        onRedo={toolbarRedo}
        onTidy={tidyGraph}
        onMicMute={toolbarMicMute}
        onSettings={toolbarSettings}
        mixerOpen={mixerOpen}
        onMixer={toolbarMixer}
        diagnosticsOpen={settings.showDiagnostics}
        onDiagnostics={toggleDiagnostics}
        timelineOpen={timelineOpen}
        onTimeline={toggleTimeline}
        onCheckRoute={toolbarCheckRoute}
      />
      {alert && <div className={`alert-bar ${alert.isError ? 'error' : ''}`} role="alert" aria-live="assertive"><span>{alert.text}</span><div className="alert-actions">{alert.action && alert.actionLabel && <button onClick={() => { send(alert.action!); setAlert(null); }}>{t(alert.actionLabel)}</button>}<button onClick={() => send('open-log') }>{t('Open log')}</button><button onClick={() => setAlert(null) }>{t('Dismiss')}</button></div></div>}
      {toast && <div className={`toast ${toast.isError ? 'error' : ''}`} role="status" aria-live="polite"><span>{toast.text}</span><button aria-label={t('Dismiss')} onClick={() => setToast(null)}>×</button></div>}
      {!catalog.perAppCaptureAvailable && (
        <div className="routing-warning-bar info" role="status">
          <Info size={15} />
          <span className="routing-warning-copy">{t('Per-app capture needs Windows 11 or Windows Server 2022. Use System audio or a virtual cable instead.')}</span>
        </div>
      )}
      {warningVisible && primaryWarning && (
        <div className={`routing-warning-bar ${primaryWarning.severity === 'info' ? 'info' : ''}`} role="alert">
          {primaryWarning.severity === 'info' ? <Info size={15} /> : <AlertTriangle size={15} />}
          <span className="routing-warning-copy">{primaryWarning.message}</span>
          {(graph.warnings?.length ?? 0) > 1 && <span className="routing-warning-count">+{(graph.warnings?.length ?? 1) - 1}</span>}
          <button className="routing-warning-action" onClick={() => setShowAudioHelp(true) }>{t('How to fix')}</button>
          <button className="routing-warning-dismiss" title={t('Dismiss warning')} aria-label={t('Dismiss warning')} onClick={() => setDismissedWarning(warningSignature)}><X /></button>
        </div>
      )}
      <div ref={workspaceRef} className={`workspace ${sidebarCollapsed ? 'sidebar-collapsed' : ''} ${mixerOpen ? 'mixer-open' : ''}`}>
        {sidebarCollapsed ? (
          <aside className="sidebar-rail" aria-label={t('Library')} title={t('Show library')} onClick={() => setSidebarCollapsed(false)}>
            <button className="sidebar-rail-button" title={t('Show library')} aria-label={t('Show library')} onClick={(event) => { event.stopPropagation(); setSidebarCollapsed(false); }}>
              <ChevronRight />
            </button>
            <span className="sidebar-rail-label">{t('Library')}</span>
          </aside>
        ) : (
          <>
            <Sidebar
              catalog={catalog}
              searchRef={searchRef}
              aliases={aliases}
              media={media}
              waveforms={mediaWaveforms}
              usedDeviceIds={usedDeviceIds}
              onAdd={quickAdd}
              onRename={setRenameLibrary}
              onDelete={setLibraryRemoval}
              onNewChain={newChain}
              onRescanPlugins={rescanPlugins}
              onEnsurePlugins={ensurePlugins}
              onWarmPanels={warmCatalogPanels}
              onEditChain={editChain}
            />
            <div className="sidebar-edge">
              <div className="sidebar-resizer" role="separator" aria-label={t('Resize library')} title={t('Drag to resize · double-click to hide')} onDoubleClick={() => setSidebarCollapsed(true)} onPointerDown={startSidebarResize} />
              <button className="sidebar-collapse-tab" title={t('Hide library')} aria-label={t('Hide library')} onClick={() => setSidebarCollapsed(true)} onPointerDown={event => event.stopPropagation()}>
                <ChevronLeft />
              </button>
            </div>
          </>
        )}
        <main
          className="graph-area"
          ref={graphElement}
          aria-label={t('Graph')}
          onDragOver={event => { event.preventDefault(); event.dataTransfer.dropEffect = 'copy'; }}
          onDrop={event => handleGraphDrop({
            event,
            screenToFlowPosition: point => flow.screenToFlowPosition(point),
            nodes: getGraphNodes(),
            findFreeSpot,
            findLinkAtPoint,
            sendAdd,
          })}
        >
          <GraphCanvas
            graph={graph}
            settings={settings}
            theme={theme}
            frames={frames}
            onFramesChange={setFrames}
            frameEditing={frameEditing}
            frameDraft={frameDraft}
            altPressed={altPressed}
            timelineOpen={timelineOpen}
            rejectedLinkId={rejectedLinkId}
            showRouteCheck={showRouteCheck}
            running={running}
            onCloseRouteCheck={() => setShowRouteCheck(false)}
            onOpenFirstRoute={() => { setShowRouteCheck(false); openFirstRoute(); }}
            onOpenMixer={() => { setShowRouteCheck(false); setMixerOpen(true); }}
            onRemoveInvalid={requestRemoveInvalid}
            confirmRecorderRemoval={confirmRecorderRemoval}
            onNodeMenu={(event, node) => {
              setCanvasMenu({ x: event.clientX, y: event.clientY, kind: 'node', id: node.id, node: node.data });
            }}
            onEdgeMenu={(event, edge) => {
              setCanvasMenu({ x: event.clientX, y: event.clientY, kind: 'edge', id: edge.id });
            }}
            onPaneMenu={(event, point) => {
              setCanvasMenu({ x: event.clientX, y: event.clientY, kind: 'pane', flowX: point.x, flowY: point.y });
            }}
            onConnectPicker={setConnectPicker}
            onCanvasClick={() => setCanvasMenu(null)}
            onFitGraph={fitGraph}
            frameTipDismissed={frameTipDismissed}
            onDismissFrameTip={() => setFrameTipDismissed(true)}
            zCounter={zCounter}
            pendingMoves={pendingMoves}
            draggingRef={draggingRef}
            connectingRef={connectingRef}
            setInteracting={setInteracting}
            flushPendingTelemetry={flushPendingTelemetry}
            onFrameMove={moveFrame}
            onFrameResize={resizeFrame}
            onFrameRename={setFrameRename}
            onFrameSaveTemplate={frame => send('save-frame-template', { id: frame.id })}
            onFrameRemove={requestRemoveFrame}
          />
          {graphNodeCount === 0 && <div className="graph-empty">
            <span className="eyebrow">{t('Start with a signal')}</span>
            <h2>{t('Build your first route')}</h2>
            <p>{t('Add a source and an output, then drag from OUT to IN. Processing nodes sit between them.')}</p>
            <div className="empty-steps"><span><b>1</b> {t('Source')}</span><span><b>2</b> {t('Processing')}</span><span><b>3</b> {t('Destination')}</span></div>
            <div className="graph-empty-actions">
              <button className="primary-button" onClick={() => quickAdd(systemItem) }>{t('Add system audio')}</button>
              <button className="tool-button" onClick={openFirstRoute}>{t('Set up my first route')}</button>
            </div>
            <small>{t('Or drag anything from the library onto the canvas.')}</small>
          </div>}
        </main>
        {mixerOpen && <MixerPanel
          sources={mixerSources}
          outputs={mixerOutputs}
          modifiers={mixerModifiers}
          links={graph.links}
          onClose={closeMixer}
          onExplain={explainMixer}
          onResizeStart={startMixerResize}
          onFocusNode={focusMixerNode}
        />}
        {timelineOpen && (
          <Suspense fallback={<div className="timeline-loading">{t('Loading timeline...')}</div>}>
            <TimelineBoundary onClose={closeTimeline} onError={closeTimeline}>
            <TimelinePanel
              state={timeline}
              automationTargets={timelineAutomationTargets}
              showIntro={timelineIntroVisible}
              onDismissIntro={dismissTimelineIntro}
              nodeIds={timelineNodeIds}
              onPlay={() => send('timeline-play')}
              onPause={() => send('timeline-pause')}
              onStop={() => send('timeline-stop')}
              onToggleRecord={() => send('timeline-record')}
              onAddTrack={() => send('timeline-add-track')}
              onImport={() => send('timeline-add-clip', { trackId: timeline.project.tracks[0]?.id ?? '' })}
              onSeek={sample => send('timeline-seek', { sample })}
              onAddClipPath={(trackId, path, startSample) => send('timeline-add-clip-path', { trackId, path, startSample })}
              onAddClipPaths={(trackId, paths, startSample) => send('timeline-add-clip-paths', { trackId, paths, startSample })}
              onAddGenerator={(trackId, nodeId, startSample) => send('timeline-add-generator', { trackId, nodeId, startSample })}
              onSetMidiNotes={(trackId, clipId, notes, controllers, bends) => send('timeline-set-midi-notes', { trackId, clipId, notes, controllers, pitchBends: bends })}
              onBakeMidi={(trackId, clipId) => send('timeline-bake-midi', { trackId, clipId })}
              onMoveClip={(trackId, clipId, startSample) => send('timeline-move-clip', { trackId, clipId, startSample })}
              onMoveClipToTrack={(fromTrackId, toTrackId, clipId, startSample) => send('timeline-move-clip-track', { fromTrackId, toTrackId, clipId, startSample })}
              onUpdateClip={(trackId, clipId, update) => send('timeline-update-clip', { trackId, clipId, ...update })}
              onStretchClip={(trackId, clipId, lengthSamples) => send('timeline-stretch-clip', { trackId, clipId, lengthSamples })}
              onSplitClip={(trackId, clipId, sample) => send('timeline-split-clip', { trackId, clipId, sample })}
              onDuplicateClip={(trackId, clipId) => send('timeline-duplicate-clip', { trackId, clipId })}
              onCrossfadeClip={(trackId, clipId) => send('timeline-crossfade-clip', { trackId, clipId })}
              onRemoveClip={(trackId, clipId) => send('timeline-remove-clip', { trackId, clipId })}
              onSetLoop={(startSample, endSample) => startSample == null ? send('timeline-loop', {}) : send('timeline-loop', { startSample, endSample })}
              onSetTempo={tempo => send('timeline-tempo', { tempo })}
              onSetTimeSignature={(numerator, denominator) => send('timeline-time-signature', { numerator, denominator })}
              onAddMarker={(startSample, endSample) => send('timeline-marker-add', { startSample, endSample })}
              onUpdateMarker={(id, name) => send('timeline-marker-update', { id, name })}
              onRemoveMarker={id => send('timeline-marker-remove', { id })}
              onCopyClips={clips => send('timeline-copy-clips', { clips })}
              onPasteClips={placements => send('timeline-paste-clipboard', { placements })}
              onNormalizeClip={(trackId, clipId) => send('timeline-normalize-clip', { trackId, clipId })}
              onReverseClip={(trackId, clipId) => send('timeline-reverse-clip', { trackId, clipId })}
              onConsolidateClips={clips => send('timeline-consolidate', { clips })}
              onConsolidateRange={(startSample, endSample) => send('timeline-consolidate', { startSample, endSample })}
              onBounce={() => send('timeline-bounce')}
              onBounceRange={() => send('timeline-bounce-range')}
              onCancelBounce={() => send('timeline-bounce-cancel')}
              onToggleMetronome={() => send('timeline-metronome', { value: !timeline.metronome })}
              onCountIn={() => send('timeline-count-in')}
              onSetCountIn={value => send('timeline-count-in-beats', { value })}
              onSetCountInOnRecord={value => send('timeline-count-in-on-record', { value })}
              onFreeze={() => send('timeline-freeze')}
              onTrackUpdate={(trackId, gain, muted, solo) => send('timeline-track-update', { trackId, gain, muted, solo })}
              onAddAutomation={(trackId, target) => send('timeline-automation-add', {
                trackId,
                nodeId: target.nodeId,
                processorIndex: target.processorIndex,
                parameterIndex: target.parameterIndex,
                value: target.value,
              })}
              onSetAutomationPoints={(trackId, laneId, points) => send('timeline-automation-points', { trackId, laneId, points })}
              onRemoveAutomation={(trackId, laneId) => send('timeline-automation-remove', { trackId, laneId })}
              onRemoveTrack={trackId => {
                const track = timeline.project.tracks.find(item => item.id === trackId);
                setTimelineTrackRemoval({ id: trackId, name: track?.name ?? t('Track') });
              }}
              onRenameTrack={(trackId, name) => setTimelineTrackRename({ id: trackId, name })}
              onShowTrackNode={(trackId, sourceNodeId) => {
                if (sourceNodeId && graph.nodes.some(node => node.id === sourceNodeId)) {
                  focusMixerNode(sourceNodeId);
                } else {
                  send('timeline-show-node', { trackId });
                }
              }}
              onUndo={() => send('timeline-undo')}
              onRedo={() => send('timeline-redo')}
              onClose={closeTimeline}
              midiTransport={settings.midiTransportActions ?? []}
              onMidiLearnTransport={action => send('midi-learn-transport', { action })}
            />
            </TimelineBoundary>
          </Suspense>
        )}
      </div>
      <StatusBar status={status} showDiagnostics={settings.showDiagnostics} />
      {showSettings && <Suspense fallback={null}><SettingsDialog settings={settings} initialTab={settingsTab} outputs={settingsOutputs} graphOutputs={graphOutputs} virtualInputs={settingsVirtualInputs} virtualOutputs={catalog.virtuals} vstPlugins={catalog.vst3Plugins} onFirstRoute={openFirstRoute} onSendSupportReport={openSupportReport} onChange={settingsChange} onClose={closeSettings} /></Suspense>}
      {connectFrom && <ConnectPickerDialog
        from={connectFrom}
        candidates={connectCandidates}
        onConnect={id => {
          const target = graph.nodes.find(node => node.id === id);
          const direction = target ? audioLinkDirection(connectFrom, target) : null;
          if (direction) {
            send('connect', { from: direction.from, to: direction.to, gain: 1, enabled: true });
          }
          setConnectPicker(null);
        }}
        onClose={() => setConnectPicker(null)}
      />}
      {trayPrompt && <TrayPromptDialog
        onKeep={() => { setTrayPrompt(false); send('close-to-tray-result', { keep: true }); }}
        onQuit={() => { setTrayPrompt(false); send('close-to-tray-result', { keep: false }); }}
        onCancel={() => { setTrayPrompt(false); send('close-to-tray-result', { cancel: true }); }}
      />}
      {showClear && <ConfirmDialog title={t('Clear routing graph')} body={t('This removes every node and cable. The current session will be replaced when you close Ruse.')} confirmLabel={t('Clear graph')} onConfirm={() => { setShowClear(false); send('clear'); }} onClose={() => setShowClear(false)} />}
      {removeInvalidIds && <ConfirmDialog title={t('Remove invalid nodes')} body={t('This removes {count} invalid nodes and their cables.', { count: removeInvalidIds.length })} confirmLabel={t('Remove invalid')} onConfirm={() => void confirmRemoveInvalid()} onClose={() => setRemoveInvalidIds(null)} />}
      {recorderRemoval && <ConfirmDialog
        title={t('Recording in progress')}
        body={t('Removing “{name}” will stop and save the current recording. Continue?', { name: recorderRemoval.title })}
        confirmLabel={t('Remove and save')}
        onConfirm={() => {
          if (recorderRemoval.resolve) recorderRemoval.resolve(true);
          else send('remove', { id: recorderRemoval.id });
          setRecorderRemoval(null);
        }}
        onClose={() => {
          recorderRemoval.resolve?.(false);
          setRecorderRemoval(null);
        }}
      />}      {frameRename && <PromptDialog
        title={t('Rename group')}
        label={t('Group name')}
        value={frameRename.name}
        submitLabel={t('Rename')}
        onSubmit={value => {
          saveFrames(framesRef.current.map(frame => frame.id === frameRename.id ? { ...frame, name: value } : frame));
          setFrameRename(null);
        }}
        onClose={() => setFrameRename(null)}
      />}
      {frameRemoval && <RemoveFrameDialog
        frameName={frameRemoval.frame.name}
        nodeCount={frameRemoval.nodeIds.length}
        onRemoveFrame={() => { removeFrameOnly(frameRemoval.frame); setFrameRemoval(null); }}
        onRemoveWithNodes={async () => {
          const removal = frameRemoval;
          const ids = removal.nodeIds;
          if (!(await confirmRecorderRemoval(ids))) return;
          removeFrameOnly(removal.frame);
          for (const id of ids) send('remove', { id });
          setFrameRemoval(null);
        }}
        onClose={() => setFrameRemoval(null)}
      />}      {renamePrompt && <PromptDialog title={t('Rename node')} label={t('Node name')} value={renamePrompt.title} submitLabel={t('Rename')} onSubmit={value => { send('rename', { id: renamePrompt.id, title: value }); setRenamePrompt(null); }} onClose={() => setRenamePrompt(null)} />}
      {renameLibrary && <PromptDialog
        title={t('Rename library item')}
        label={t('Display name')}
        value={aliases[catalogKey(renameLibrary)] ?? renameLibrary.name}
        submitLabel={t('Rename')}
        onSubmit={value => {
          setAliases(current => ({ ...current, [catalogKey(renameLibrary)]: value }));
          setRenameLibrary(null);
        }}
        onClose={() => setRenameLibrary(null)}
      />}
      {libraryRemoval && <ConfirmDialog
        title={t('Delete {name}', { name: libraryRemoval.name })}
        body={t('This removes it from the library. Nodes already on the canvas are not affected.')}
        confirmLabel={t('Delete')}
        onConfirm={() => {
          send(libraryRemoval.kind === 'chain' ? 'chain-delete' : 'template-delete', { name: libraryRemoval.name });
          setLibraryRemoval(null);
        }}
        onClose={() => setLibraryRemoval(null)}
      />}
      {timelineTrackRemoval && <ConfirmDialog
        title={t('Remove timeline track')}
        body={t('Remove track “{name}” and all of its clips? Its track node will also be removed.', { name: timelineTrackRemoval.name })}
        confirmLabel={t('Remove')}
        onConfirm={() => {
          send('timeline-remove-track', { trackId: timelineTrackRemoval.id });
          setTimelineTrackRemoval(null);
        }}
        onClose={() => setTimelineTrackRemoval(null)}
      />}
      {timelineTrackRename && <PromptDialog
        title={t('Rename track')}
        label={t('Track name')}
        value={timelineTrackRename.name}
        submitLabel={t('Rename')}
        onSubmit={value => {
          send('timeline-track-rename', { trackId: timelineTrackRename.id, name: value });
          setTimelineTrackRename(null);
        }}
        onClose={() => setTimelineTrackRename(null)}
      />}
      {chainEditor && <ChainEditorDialog
        request={chainEditor}
        effects={catalog.effects.filter(item => item.id !== 'transcriber' && item.id !== 'translator')}
        onSave={request => {
          send('chain-save', {
            name: request.name,
            previousName: request.previousName ?? '',
            nodeId: request.nodeId ?? '',
            elements: request.elements.map(element => ({ typeId: element.typeId, parameters: element.parameters })),
          });
          setChainEditor(null);
        }}
        onDelete={name => {
          send('chain-delete', { name });
          setChainEditor(null);
        }}
        onClose={() => setChainEditor(null)}
      />}
      {canvasMenu && <div className="context-layer" onPointerDown={event => { if (event.target === event.currentTarget) setCanvasMenu(null); } }>
        <div className="context-menu" role="menu" aria-label={t('Canvas')} onKeyDown={onContextMenuKeyDown} style={{ left: menuLeft, top: menuTop } }>
          {canvasMenu.kind === 'node' && menuNode && <>
            <button role="menuitem" tabIndex={-1} onClick={() => { setRenamePrompt({ id: menuNode.id, title: menuNode.title }); setCanvasMenu(null); } }><Pencil /> <span className="menu-label">{t('Rename')}</span></button>
            <button role="menuitem" tabIndex={-1} onClick={() => { send('duplicate', { id: menuNode.id }); setCanvasMenu(null); } }><Copy /> <span className="menu-label">{t('Duplicate')}</span> <kbd>{SHORTCUTS.duplicate}</kbd></button>
            {menuNode.isVst3 && !menuNode.isVst3Instrument && <button role="menuitem" tabIndex={-1} onClick={() => { send('vst3-use-as-instrument', { id: menuNode.id }); setCanvasMenu(null); } }><AudioLines /> <span className="menu-label">{t('Use as instrument')}</span></button>}
            {menuNode.isVst3Instrument && <button role="menuitem" tabIndex={-1} onClick={() => { send('timeline-add-midi-clip', { id: menuNode.id }); setCanvasMenu(null); } }><Plus /> <span className="menu-label">{t('New MIDI clip')}</span></button>}
            {menuNode.faulted && <button role="menuitem" tabIndex={-1} onClick={() => { send('retry-effects', { id: menuNode.id }); setCanvasMenu(null); } }><RefreshCw /> <span className="menu-label">{t('Retry effects')}</span></button>}
            {menuNode.canFreezeEffects && <button role="menuitem" tabIndex={-1} onClick={() => { send('freeze-effects', { id: menuNode.id }); setCanvasMenu(null); } }><Snowflake /> <span className="menu-label">{t('Freeze effects')}</span></button>}
            <button role="menuitem" tabIndex={-1} onClick={() => { send('mute', { id: menuNode.id, value: !menuNode.muted }); setCanvasMenu(null); } }>{menuNode.muted ? <Volume2 /> : <VolumeX />} <span className="menu-label">{menuNode.muted ? t('Unmute node') : t('Mute node')}</span> <kbd>{SHORTCUTS.muteSelected}</kbd></button>
            {menuNode.isDbMeter && <button role="menuitem" tabIndex={-1} onClick={() => { send('db-meter-orientation', { id: menuNode.id, vertical: !menuDbVertical }); setCanvasMenu(null); } }><ArrowUpDown /> <span className="menu-label">{menuDbVertical ? t('Make horizontal') : t('Make vertical')}</span></button>}
            <button role="menuitem" tabIndex={-1} onClick={() => { send('disconnect-node', { id: menuNode.id }); setCanvasMenu(null); } }><Unplug /> <span className="menu-label">{t('Disconnect routes')}</span></button>
            <div className="menu-separator" role="separator" />
            <button role="menuitem" tabIndex={-1} className="danger" onClick={async () => { const id = menuNode.id; setCanvasMenu(null); if (await confirmRecorderRemoval([id])) send('remove', { id }); } }><Trash2 /> <span className="menu-label">{t('Remove node')}</span> <kbd>{SHORTCUTS.remove}</kbd></button>
          </>}
          {canvasMenu.kind === 'edge' && menuLink && <>
            {menuLink.kind === 'direct' && <>
              <button role="menuitem" tabIndex={-1} aria-pressed={menuLink.native === true} title={menuLink.nativeBlockedReason || undefined} onClick={() => { send('link-native', { id: menuLink.id, value: menuLink.native !== true }); setCanvasMenu(null); } }><Zap /> <span className="menu-label">{t('Native passthrough (this cable)')}{menuLink.native === true ? ' ✓' : ''}</span></button>
              {menuLink.nativeFallback && <button role="menuitem" tabIndex={-1} onClick={() => { send('link-native-cancel-restore', { id: menuLink.id }); setCanvasMenu(null); } }><Zap /> <span className="menu-label">{t('Cancel native restore')}</span></button>}
              <button role="menuitem" tabIndex={-1} onClick={() => { openExplainer('native'); setCanvasMenu(null); } }><Info /> <span className="menu-label">{t('About native passthrough')}</span></button>
            </>}
            {menuLink.kind === 'sidechain' && <>
              <div className="context-control">
                <span>{t('Key level')}</span>
                <input
                  type="range"
                  min={0}
                  max={1.5}
                  step={0.01}
                  value={menuLink.gain ?? 1}
                  onChange={event => send('link-gain', { id: menuLink.id, value: Number(event.target.value) })}
                />
                <span>{Math.round((menuLink.gain ?? 1) * 100)}%</span>
              </div>
              <button role="menuitem" tabIndex={-1} aria-pressed={menuLink.inverted === true} onClick={() => send('link-polarity', { id: menuLink.id, value: menuLink.inverted !== true })}><RefreshCw /> <span className="menu-label">{t('Invert key')}{menuLink.inverted === true ? ' ✓' : ''}</span></button>
              <button role="menuitem" tabIndex={-1} aria-pressed={menuLink.enabled === false} onClick={() => send('link-enabled', { id: menuLink.id, value: menuLink.enabled === false })}><VolumeX /> <span className="menu-label">{menuLink.enabled === false ? t('Unmute key') : t('Mute key')}</span></button>
            </>}
            <button role="menuitem" tabIndex={-1} className="danger" onClick={() => { send('disconnect', { id: menuLink.id }); setCanvasMenu(null); } }><Unplug /> <span className="menu-label">{t('Disconnect cable')}</span></button>
          </>}
          {canvasMenu.kind === 'pane' && <>
            <button role="menuitem" tabIndex={-1} onClick={() => {
              if (canvasMenu.flowX != null && canvasMenu.flowY != null) sendAdd(systemItem, findFreeSpot({ x: canvasMenu.flowX, y: canvasMenu.flowY }));
              setCanvasMenu(null);
            } }><Plus /> <span className="menu-label">{t('Add system audio')}</span></button>
            <button role="menuitem" tabIndex={-1} onClick={() => { fitGraph(); setCanvasMenu(null); } }><Maximize2 /> <span className="menu-label">{t('Fit graph')}</span> <kbd>{SHORTCUTS.fit}</kbd></button>
            <button role="menuitem" tabIndex={-1} onClick={tidyGraph }><LayoutGrid /> <span className="menu-label">{t('Tidy up')}</span> <kbd>{SHORTCUTS.tidy}</kbd></button>
            <div className="menu-separator" role="separator" />
            <button role="menuitem" tabIndex={-1} className="danger" onClick={() => { setCanvasMenu(null); void requestClear(); } }><Trash2 /> <span className="menu-label">{t('Clear graph')}</span></button>
          </>}
        </div>
      </div>}
      {explainer && <Suspense fallback={null}><ExplainerDialog id={explainer} onClose={() => setExplainer(null)} /></Suspense>}
      {firstRouteOpen && <Suspense fallback={null}><FirstRouteDialog catalog={catalog} result={firstRouteResult} onClose={() => setFirstRouteOpen(false)} /></Suspense>}
      {processPicker && <Suspense fallback={null}><ProcessPickerDialog nodeId={processPicker.id} nodeTitle={processPicker.title} processId={processPicker.processId} processName={processPicker.processName} apps={catalog.apps} onClose={() => setProcessPicker(null)} /></Suspense>}
      {showSupportReport && <Suspense fallback={null}><SupportReportDialog onClose={() => setShowSupportReport(false)} /></Suspense>}
      {storageChoice && <StorageFolderDialog
        kind={storageChoice.kind}
        path={storageChoice.path}
        onConfirm={copyExisting => { send('set-storage-location', { kind: storageChoice.kind, path: storageChoice.path, migrate: copyExisting }); setStorageChoice(null); }}
        onClose={() => setStorageChoice(null)}
      />}
      {welcomeOpen && <Suspense fallback={null}><WelcomeWizard
        settings={settings}
        firstRun={welcomeFirstRun}
        onChange={next => { setSettings(next); sendSettings(next); }}
        onClose={() => { setWelcomeOpen(false); setWelcomeFirstRun(false); send('onboarding-complete'); }}
        onOpenFirstRoute={() => { setWelcomeOpen(false); setWelcomeFirstRun(false); send('onboarding-complete'); openFirstRoute(); }}
        onCreateDesktopShortcut={() => send('create-desktop-shortcut')}
      /></Suspense>}
      {showAudioHelp && <DuplicateAudioDialog warning={primaryWarning} onClose={() => setShowAudioHelp(false)} />}
      {lyrics && <Suspense fallback={null}><LyricsPanel
        state={lyrics}
        onOffset={offsetMs => {
          setLyrics({ ...lyrics, offsetMs });
          send('lyrics-offset', { id: lyrics.nodeId, offsetMs });
        }}
        onRefresh={() => send('lyrics-find', { id: lyrics.nodeId, refresh: true })}
        onImport={() => send('lyrics-import', { id: lyrics.nodeId })}
        onClear={() => {
          send('lyrics-clear', { id: lyrics.nodeId });
          setLyrics(null);
        }}
        onScore={() => send('score-open', { id: lyrics.nodeId })}
        onClose={() => setLyrics(null)}
      /></Suspense>}
      {scoreNodeId && <Suspense fallback={null}><ScorePanel
        inputs={catalog.inputs}
        lyrics={lyrics?.nodeId === scoreNodeId ? lyrics : null}
        onStart={(latencyMs, tolerance, micDeviceId) => send('score-start', {
          id: scoreNodeId,
          latencyMs,
          tolerance,
          micDeviceId,
        })}
        onStop={() => send('score-stop')}
        onLatency={value => send('score-latency', { value })}
        onClose={() => {
          send('score-close');
          setScoreNodeId(null);
          void loadScoreStore().then(store => {
            store.publishScore(null);
            store.publishScoreNotes([]);
          });
        }}
      /></Suspense>}
    </div>
    {startup.visible && (
      <div className={`startup-overlay ${startup.slow ? 'startup-slow' : ''}`} role={startup.slow ? 'alert' : 'status'} aria-live={startup.slow ? 'assertive' : 'polite'}>
        <div className="startup-card">
          <div className="startup-logo"><AudioLines size={26} /></div>
          <strong>{t('Starting Ruse')}</strong>
          <div className="startup-progress"><span style={{ width: `${Math.round(startup.progress * 100)}%` }} /></div>
          <small>{startup.slow ? t('This is taking longer than expected. The audio engine may still be starting.') : t('Preparing audio engine...')}</small>
          {startup.slow && (
            <div className="startup-actions">
              <button type="button" className="small-button" onClick={() => send('open-log')}>{t('Open log')}</button>
              <button type="button" className="small-button" onClick={() => window.location.reload()}>{t('Reload interface')}</button>
              <button type="button" className="small-button" onClick={() => setStartup(current => ({ ...current, visible: false }))}>{t('Continue')}</button>
            </div>
          )}
        </div>
      </div>
    )}
    </I18nProvider>
  );
}
