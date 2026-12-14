/**
 * Detects machines where the expensive canvas effects should be reduced:
 * software WebGL renderers (SwiftShader, WARP, llvmpipe), very low memory, or
 * only a couple of CPU cores. The result is applied as `data-perf="low"` on the
 * document root; the CSS layer then removes shadows, glow and connector
 * animation without touching the user's saved settings.
 */

const SOFTWARE_RENDERER = /swiftshader|llvmpipe|softpipe|software|microsoft basic|basic render|warp/i;

export function shouldUseLowEffects({
  renderer,
  hardwareConcurrency,
  deviceMemory,
}: {
  renderer: string | null;
  hardwareConcurrency: number;
  deviceMemory: number | null;
}): boolean {
  // No WebGL context at all is the strongest signal.
  if (!renderer) return true;
  if (SOFTWARE_RENDERER.test(renderer)) return true;
  if (deviceMemory != null && deviceMemory > 0 && deviceMemory <= 4) return true;
  if (hardwareConcurrency > 0 && hardwareConcurrency <= 2) return true;
  return false;
}

function webGlRenderer(): string | null {
  try {
    const canvas = document.createElement('canvas');
    const gl = canvas.getContext('webgl2') ?? canvas.getContext('webgl');
    if (!gl) return null;
    const debug = gl.getExtension('WEBGL_debug_renderer_info');
    const renderer = String(
      (debug ? gl.getParameter(debug.UNMASKED_RENDERER_WEBGL) : gl.getParameter(gl.RENDERER)) ?? '',
    );
    gl.getExtension('WEBGL_lose_context')?.loseContext();
    return renderer || null;
  } catch {
    return null;
  }
}

export function applyRenderProfile(): 'low' | 'full' {
  const memory = (navigator as Navigator & { deviceMemory?: number }).deviceMemory;
  const low = shouldUseLowEffects({
    renderer: webGlRenderer(),
    hardwareConcurrency: navigator.hardwareConcurrency ?? 0,
    deviceMemory: typeof memory === 'number' ? memory : null,
  });
  const profile = low ? 'low' : 'full';
  document.documentElement.dataset.perf = profile;
  return profile;
}
