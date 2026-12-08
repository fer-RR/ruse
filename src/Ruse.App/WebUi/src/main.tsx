import React from 'react';
import ReactDOM from 'react-dom/client';
import { ReactFlowProvider } from '@xyflow/react';
import { LucideProvider } from 'lucide-react';
import '@xyflow/react/style.css';
import App from './App';
import AppErrorBoundary from './components/AppErrorBoundary';
import './themes/dark.css';
import './styles.css';
import { ensureLanguage, normalizeLanguage } from './i18n';
import { ensureThemeStyles } from './themeStyles';
import type { ThemeId } from './themes';
import { THEME_IDS } from './themes';

function storedTheme(): ThemeId {
  try {
    const value = localStorage.getItem('ruse.theme');
    return THEME_IDS.includes(value as ThemeId) ? value as ThemeId : 'dark';
  } catch {
    return 'dark';
  }
}

function storedLanguage() {
  try {
    return normalizeLanguage(localStorage.getItem('ruse.language'));
  } catch {
    return 'en' as const;
  }
}

const root = ReactDOM.createRoot(document.getElementById('root')!);
const initialTheme = storedTheme();
const initialLanguage = storedLanguage();

function render(theme: ThemeId) {
  document.documentElement.dataset.theme = theme;
  root.render(
    <React.StrictMode>
      <LucideProvider size={14} strokeWidth={1.8}>
        <ReactFlowProvider>
          <AppErrorBoundary>
            <App />
          </AppErrorBoundary>
        </ReactFlowProvider>
      </LucideProvider>
    </React.StrictMode>,
  );
}

async function boot(theme: ThemeId) {
  await ensureLanguage(initialLanguage).catch(() => {});
  render(theme);
}

if (initialTheme === 'dark') {
  void boot('dark');
} else {
  void ensureThemeStyles(initialTheme)
    .then(() => boot(initialTheme))
    .catch(() => boot('dark'));
}
