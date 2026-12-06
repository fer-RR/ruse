export const MIDI_TRANSPORT_LABELS: Record<string, string> = {
  'play-pause': 'Play / Pause',
  stop: 'Stop',
  record: 'Record',
  rewind: 'Rewind to start',
  forward: 'Forward 5 seconds',
  loop: 'Loop',
  metronome: 'Metronome',
  routing: 'Routing start / stop',
};

export function midiTransportLabel(action: string): string {
  return MIDI_TRANSPORT_LABELS[action] ?? action;
}

export function midiTransportBinding(
  actions: Array<{ action: string; binding: string }> | undefined,
  action: string,
): string {
  return actions?.find(item => item.action === action)?.binding ?? '';
}
