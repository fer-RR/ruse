import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseSync } from 'oxc-parser';

const webRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const sourceRoot = path.join(webRoot, 'src');
const localeRoot = path.join(sourceRoot, 'locales');

function walk(directory) {
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
    const full = path.join(directory, entry.name);
    return entry.isDirectory() ? walk(full) : [full];
  });
}

function parse(file) {
  return parseSync(file, fs.readFileSync(file, 'utf8')).program;
}

function visit(node, callback, parent = null) {
  if (!node || typeof node !== 'object') return;
  if (typeof node.type === 'string') callback(node, parent);
  for (const [key, value] of Object.entries(node)) {
    if (key === 'parent') continue;
    if (Array.isArray(value)) {
      for (const item of value) visit(item, callback, node);
    } else if (value && typeof value === 'object' && typeof value.type === 'string') {
      visit(value, callback, node);
    }
  }
}

function textOf(node) {
  if (!node) return null;
  if (node.type === 'Literal' && typeof node.value === 'string') return node.value;
  if (node.type === 'TemplateLiteral' && node.expressions.length === 0) {
    return node.quasis[0]?.value?.cooked ?? null;
  }
  return null;
}

function sourceKeys() {
  const keys = new Set();
  for (const file of walk(sourceRoot)) {
    if (!/\.tsx?$/.test(file) || file.startsWith(localeRoot + path.sep)) continue;
    visit(parse(file), (node, parent) => {
      if (node.type === 'CallExpression' && node.callee?.type === 'Identifier') {
        const arg = node.callee.name === 't'
          ? node.arguments[0]
          : node.callee.name === 'translate'
            ? node.arguments[1]
            : undefined;
        const key = textOf(arg);
        if (key !== null) keys.add(key);
      }

      // SettingsSection translates its title internally, so raw JSX titles
      // are keys even though they do not appear in a t(...) call.
      if (node.type === 'JSXAttribute' &&
          node.name?.name === 'title' &&
          parent?.type === 'JSXOpeningElement' &&
          parent.name?.name === 'SettingsSection') {
        const key = textOf(node.value);
        if (key !== null) keys.add(key);
      }
    });
  }
  return keys;
}

function localeEntries(file) {
  const entries = new Map();
  const duplicates = [];
  visit(parse(file), node => {
    if (node.type !== 'VariableDeclaration') return;
    for (const declarator of node.declarations) {
      const init = declarator.init;
      if (!init || init.type !== 'ObjectExpression') continue;
      for (const property of init.properties) {
        if (property.type !== 'Property' || property.computed) continue;
        const key = property.key.type === 'Identifier'
          ? property.key.name
          : textOf(property.key);
        const value = textOf(property.value);
        if (key === null || value === null) continue;
        if (entries.has(key)) duplicates.push(key);
        else entries.set(key, value);
      }
    }
  });
  return { entries, duplicates };
}

function placeholders(text) {
  return new Set([...text.matchAll(/\{([A-Za-z0-9_]+)\}/g)].map(match => match[1]));
}

const LANGUAGE_NEUTRAL = new Set([
  'LIVE', 'CLIP', 'RAM', 'GPU', 'VRAM', 'M', 'S', 'A', 'B', 'RMS', 'DC L / R',
  'WAV, MP3, FLAC', 'OPUS-MT (ONNX)', 'DeepFilterNet (optional)', '20 Hz - 20 kHz',
  'Ruse', 'Ruse Recordings', 'Ruse Samples', 'Control API',
  'Routing', 'Master', 'Info', 'Navigation', 'System', 'Test', 'Optional', 'Amplitude',
  'Audio', 'Threads', 'Original', 'Solo', 'Sends', 'Mixer', 'Loop', 'Hardware', 'Pause',
  'Position', 'Plugins', 'Updates', 'Port', 'Timeline', 'Automation', 'Tempo', 'Count-in',
  'Samples', 'Offline', 'Marker', 'Region', 'Host', 'Chat', 'Text', 'Controller',
  'Auto ({ms} ms)', 'Bitrate', 'Bits', 'Frames', 'Balance', 'Support', 'Name', 'total',
  'Manual', 'Experimental', 'Timbre', 'Pitch bend', 'Pre', 'Post', 'Sources', 'Applications',
  'Destinations', 'Microphone - capture', 'Source', 'Destination', 'Gain (0-200%)',
  'Diagnostics', 'Licences', 'Actions', 'Max', 'Capture (sources)', 'Application',
  'Microphone', 'Interface', 'Triangle', 'Auto-tune', 'Message', 'notes',
  'GPU: {device}', 'GPU: ~{size} GB VRAM', 'Bus A', 'Bus B', 'API URL', 'Crest', 'Note',
  'Silence', 'Date', 'Type', 'Pan', 'Mix', 'Fine',
]);

const keys = sourceKeys();
for (const key of [
  'Network',
  'Live speech',
  'Guided setup',
  'Show the timeline',
  'Start or stop the timeline',
]) {
  keys.add(key);
}
const locales = fs.readdirSync(localeRoot)
  .filter(name => name.endsWith('.ts'))
  .map(name => ({ name: name.replace(/\.ts$/, ''), ...localeEntries(path.join(localeRoot, name)) }));

let failed = false;
for (const locale of locales) {
  const missing = [...keys].filter(key => !locale.entries.has(key));
  const placeholderErrors = [];
  for (const key of keys) {
    const value = locale.entries.get(key);
    if (value === undefined) continue;
    const expected = placeholders(key);
    const actual = placeholders(value);
    if (expected.size !== actual.size || [...expected].some(name => !actual.has(name))) {
      placeholderErrors.push(key);
    }
  }

  if (missing.length || locale.duplicates.length || placeholderErrors.length) {
    failed = true;
    console.log(`\n${locale.name}: ${missing.length} missing, ` +
      `${locale.duplicates.length} duplicate, ${placeholderErrors.length} placeholder mismatch`);
    for (const key of missing) console.log(`  missing: ${JSON.stringify(key)}`);
    for (const key of locale.duplicates) console.log(`  duplicate: ${JSON.stringify(key)}`);
    for (const key of placeholderErrors) console.log(`  placeholders: ${JSON.stringify(key)}`);
  } else {
    console.log(`${locale.name}: OK (${locale.entries.size} entries)`);
  }
  const untranslated = [...keys].filter(key => !LANGUAGE_NEUTRAL.has(key) && locale.entries.get(key) === key);
  if (untranslated.length > 0) {
    console.log(`  note: ${untranslated.length} value(s) still match English: ${untranslated.join(' | ')}`);
  }
}

if (failed) process.exitCode = 1;
