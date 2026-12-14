import { describe, expect, it } from 'vitest';
import { shouldUseLowEffects } from './rendererProfile';

describe('shouldUseLowEffects', () => {
  it('uses low effects when WebGL is unavailable', () => {
    expect(shouldUseLowEffects({ renderer: null, hardwareConcurrency: 16, deviceMemory: 16 })).toBe(true);
  });

  it('detects software renderers', () => {
    for (const renderer of [
      'Google SwiftShader',
      'llvmpipe (LLVM 15.0.7, 256 bits)',
      'Microsoft Basic Render Driver',
      'ANGLE (Microsoft, Microsoft Basic Render Driver Direct3D11 vs_5_0 ps_5_0)',
      'WARP',
    ]) {
      expect(shouldUseLowEffects({ renderer, hardwareConcurrency: 16, deviceMemory: 16 })).toBe(true);
    }
  });

  it('keeps full effects on a normal GPU', () => {
    expect(shouldUseLowEffects({
      renderer: 'ANGLE (NVIDIA, NVIDIA GeForce RTX 4080 Direct3D11 vs_5_0 ps_5_0)',
      hardwareConcurrency: 24,
      deviceMemory: 32,
    })).toBe(false);
  });

  it('uses low effects on low memory or very few cores', () => {
    expect(shouldUseLowEffects({
      renderer: 'ANGLE (Intel, Intel UHD Graphics Direct3D11 vs_5_0 ps_5_0)',
      hardwareConcurrency: 8,
      deviceMemory: 4,
    })).toBe(true);
    expect(shouldUseLowEffects({
      renderer: 'ANGLE (Intel, Intel UHD Graphics Direct3D11 vs_5_0 ps_5_0)',
      hardwareConcurrency: 2,
      deviceMemory: 8,
    })).toBe(true);
  });

  it('does not guess when memory is unavailable', () => {
    expect(shouldUseLowEffects({
      renderer: 'ANGLE (Intel, Intel UHD Graphics Direct3D11 vs_5_0 ps_5_0)',
      hardwareConcurrency: 8,
      deviceMemory: null,
    })).toBe(false);
  });
});
