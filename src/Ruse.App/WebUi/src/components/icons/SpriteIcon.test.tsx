// @vitest-environment jsdom
import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it } from 'vitest';
import { IconSprite, LucideProvider, Play, Settings } from './index';

afterEach(cleanup);

describe('icon sprite', () => {
  it('renders one symbol per unique icon and points uses at it', () => {
    render(
      <LucideProvider size={14} strokeWidth={1.8}>
        <IconSprite />
        <Play aria-label="Play" />
        <Settings aria-label="Settings" />
      </LucideProvider>,
    );

    const play = screen.getByLabelText('Play');
    expect(play.getAttribute('width')).toBe('14');
    expect(play.getAttribute('height')).toBe('14');
    expect(play.getAttribute('stroke-width')).toBe('1.8');
    expect(play.querySelector('use')?.getAttribute('href')).toBe('#ruse-icon-play');
    expect(document.getElementById('ruse-icon-play')?.tagName.toLowerCase()).toBe('symbol');

    const settings = screen.getByLabelText('Settings');
    expect(settings.querySelector('use')?.getAttribute('href')).toBe('#ruse-icon-settings');
    expect(document.getElementById('ruse-icon-settings')?.tagName.toLowerCase()).toBe('symbol');
  });

  it('supports absolute stroke widths without changing the icon box', () => {
    render(
      <LucideProvider size={24} strokeWidth={2}>
        <IconSprite />
        <Play aria-label="Absolute" size={12} strokeWidth={2} absoluteStrokeWidth />
      </LucideProvider>,
    );

    const icon = screen.getByLabelText('Absolute');
    expect(icon.getAttribute('width')).toBe('12');
    expect(icon.getAttribute('stroke-width')).toBe('4');
  });
});
