// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import LazySelect from './LazySelect';

afterEach(cleanup);

const notes = Array.from({ length: 128 }, (_, note) => ({
  value: String(note),
  label: `Note ${note}`,
}));

function renderSelect(onChange = vi.fn()) {
  render(
    <LazySelect
      value="60"
      options={notes}
      onChange={onChange}
      ariaLabel="Target note"
    />,
  );
  return { onChange, select: screen.getByLabelText('Target note') as HTMLSelectElement };
}

describe('LazySelect', () => {
  it('mounts the list only while the picker is open', () => {
    const { select } = renderSelect();
    expect(select.options.length).toBe(1);

    fireEvent.pointerDown(select, { bubbles: true, cancelable: true });
    expect(select.options.length).toBe(128);

    fireEvent.pointerDown(document.body, { bubbles: true, cancelable: true });
    expect(select.options.length).toBe(1);
  });

  it('collapses on Escape and reports the chosen value', () => {
    const { onChange, select } = renderSelect();
    fireEvent.pointerDown(select, { bubbles: true, cancelable: true });
    expect(select.options.length).toBe(128);

    fireEvent.keyDown(document, { key: 'Escape' });
    expect(select.options.length).toBe(1);

    fireEvent.pointerDown(select, { bubbles: true, cancelable: true });
    fireEvent.change(select, { target: { value: '64' } });
    expect(onChange).toHaveBeenCalledWith('64');
    expect(select.options.length).toBe(1);
  });

  it('keeps an unknown value visible instead of showing the first option', () => {
    render(
      <LazySelect
        value="custom"
        options={notes}
        onChange={vi.fn()}
        ariaLabel="Speed"
      />,
    );
    const select = screen.getByLabelText('Speed') as HTMLSelectElement;
    expect(select.value).toBe('custom');
    expect(select.options[0].textContent).toBe('custom');

    fireEvent.pointerDown(select, { bubbles: true, cancelable: true });
    expect(select.value).toBe('custom');
    expect(select.options.length).toBe(129);
  });
});
