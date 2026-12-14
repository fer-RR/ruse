import { createContext, createElement, forwardRef, useContext } from 'react';
import type { ReactNode, SVGProps } from 'react';
import { ICON_SYMBOLS } from './iconData';

export interface LucideProps extends Omit<SVGProps<SVGSVGElement>, 'ref'> {
  size?: string | number;
  absoluteStrokeWidth?: boolean;
  nonScalingStroke?: boolean;
}

interface IconContextValue {
  size: string | number;
  strokeWidth: string | number;
  color: string;
  absoluteStrokeWidth: boolean;
  nonScalingStroke: boolean;
  className: string;
}

const defaultContext: IconContextValue = {
  size: 24,
  strokeWidth: 2,
  color: 'currentColor',
  absoluteStrokeWidth: false,
  nonScalingStroke: false,
  className: '',
};

const IconContext = createContext<IconContextValue>(defaultContext);

export function LucideProvider({
  size,
  strokeWidth,
  color,
  absoluteStrokeWidth,
  nonScalingStroke,
  className,
  children,
}: Partial<IconContextValue> & { children: ReactNode }) {
  const parent = useContext(IconContext);
  const value: IconContextValue = {
    size: size ?? parent.size,
    strokeWidth: strokeWidth ?? parent.strokeWidth,
    color: color ?? parent.color,
    absoluteStrokeWidth: absoluteStrokeWidth ?? parent.absoluteStrokeWidth,
    nonScalingStroke: nonScalingStroke ?? parent.nonScalingStroke,
    className: className ?? parent.className,
  };
  return <IconContext.Provider value={value}>{children}</IconContext.Provider>;
}

function symbolId(name: string) {
  return `ruse-icon-${name}`;
}

/**
 * One hidden sprite for the whole document. Every icon then costs an <svg>
 * and a <use>; the path/circle geometry exists once per unique symbol.
 */
export function IconSprite() {
  return (
    <svg
      aria-hidden="true"
      focusable="false"
      width="0"
      height="0"
      style={{ position: 'absolute', width: 0, height: 0, overflow: 'hidden' }}
    >
      {ICON_SYMBOLS.map(symbol => (
        <symbol key={symbol.name} id={symbolId(symbol.name)} viewBox="0 0 24 24">
          {symbol.node.map(([tag, attributes], index) =>
            createElement(tag, { ...attributes, key: index }))}
        </symbol>
      ))}
    </svg>
  );
}

export const SpriteIcon = forwardRef<SVGSVGElement, LucideProps & { name: string }>(
  function SpriteIcon(
    {
      name,
      size,
      width,
      height,
      strokeWidth,
      absoluteStrokeWidth,
      nonScalingStroke,
      color,
      className,
      children,
      ...rest
    },
    ref,
  ) {
    const context = useContext(IconContext);
    const resolvedWidth = width ?? size ?? context.size;
    const resolvedHeight = height ?? size ?? context.size;
    const resolvedStroke = strokeWidth ?? context.strokeWidth;
    const absolute = absoluteStrokeWidth ?? context.absoluteStrokeWidth;
    const numericSize = Number(resolvedWidth);
    const effectiveStroke = absolute && Number.isFinite(numericSize) && numericSize > 0
      ? Number(resolvedStroke) * 24 / numericSize
      : resolvedStroke;
    const userAttributes = rest as Record<string, unknown>;
    const hasAccessibleName = Boolean(
      userAttributes['aria-label'] ||
      userAttributes['aria-labelledby'] ||
      userAttributes.role ||
      userAttributes.title,
    );

    return (
      <svg
        ref={ref}
        xmlns="http://www.w3.org/2000/svg"
        width={resolvedWidth}
        height={resolvedHeight}
        viewBox="0 0 24 24"
        fill="none"
        stroke={color ?? context.color}
        strokeWidth={effectiveStroke}
        strokeLinecap="round"
        strokeLinejoin="round"
        className={className ?? context.className}
        aria-hidden={hasAccessibleName ? undefined : true}
        {...rest}
      >
        <use
          href={`#${symbolId(name)}`}
          vectorEffect={(nonScalingStroke ?? context.nonScalingStroke) ? 'non-scaling-stroke' : undefined}
        />
        {children}
      </svg>
    );
  },
);
