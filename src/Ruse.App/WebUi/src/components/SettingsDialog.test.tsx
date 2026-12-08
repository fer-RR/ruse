// @vitest-environment jsdom
import { render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import SettingsDialog from './SettingsDialog';
import { demoSettings } from '../demo';

describe('SettingsDialog', () => {
  it('renders the behavior tab after being split into a lazy chunk', () => {
    render(
      <SettingsDialog
        settings={demoSettings}
        outputs={[]}
        onClose={vi.fn()}
        onChange={vi.fn()}
      />,
    );
    expect(screen.getByRole('dialog', { name: /Settings/i })).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: /Behavior/i })).toHaveAttribute('aria-selected', 'true');
  });
});
