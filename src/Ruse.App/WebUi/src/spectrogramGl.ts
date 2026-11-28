import { nextRingSlot } from './spectrogramCodec';

const VERTEX_SOURCE = `#version 300 es
in vec2 aPos;
out vec2 vUv;
void main() {
  vUv = aPos * 0.5 + 0.5;
  gl_Position = vec4(aPos, 0.0, 1.0);
}`;

const FRAGMENT_SOURCE = `#version 300 es
precision highp float;
uniform sampler2D uData;
uniform sampler2D uLut;
uniform int uCap;
uniform int uBands;
uniform int uWrite;
in vec2 vUv;
out vec4 outColor;
void main() {
  int logical = clamp(int(floor(vUv.x * float(uCap))), 0, uCap - 1);
  int slot = (uWrite + 1 + logical) % uCap;
  float band = clamp(vUv.y * float(uBands - 1) + 0.5, 0.5, float(uBands) - 0.5);
  vec2 uv = vec2((float(slot) + 0.5) / float(uCap), band / float(uBands));
  float value = texture(uData, uv).r;
  outColor = texture(uLut, vec2(value, 0.5));
}`;

/** WebGL2 data layer for the spectrogram. Falls back when WebGL2 is absent. */
export class SpectrogramGlRenderer {
  private readonly gl: WebGL2RenderingContext;
  private readonly program: WebGLProgram;
  private readonly dataTexture: WebGLTexture;
  private readonly lutTexture: WebGLTexture;
  private readonly vao: WebGLVertexArrayObject;
  private readonly buffer: WebGLBuffer;
  private readonly uData: WebGLUniformLocation;
  private readonly uLut: WebGLUniformLocation;
  private readonly uCap: WebGLUniformLocation;
  private readonly uBands: WebGLUniformLocation;
  private readonly uWrite: WebGLUniformLocation;
  private capacity = 0;
  private bands = 0;
  private write = 0;
  private palette = -1;

  constructor(canvas: HTMLCanvasElement) {
    const gl = canvas.getContext('webgl2', {
      alpha: false,
      antialias: false,
      preserveDrawingBuffer: false,
    });
    if (!gl) {
      throw new Error('WebGL2 is unavailable.');
    }

    this.gl = gl;
    const vertex = this.compile(gl.VERTEX_SHADER, VERTEX_SOURCE);
    const fragment = this.compile(gl.FRAGMENT_SHADER, FRAGMENT_SOURCE);
    const program = gl.createProgram();
    if (!program) throw new Error('Could not create the spectrogram program.');
    gl.attachShader(program, vertex);
    gl.attachShader(program, fragment);
    gl.bindAttribLocation(program, 0, 'aPos');
    gl.linkProgram(program);
    gl.deleteShader(vertex);
    gl.deleteShader(fragment);
    if (!gl.getProgramParameter(program, gl.LINK_STATUS)) {
      const message = gl.getProgramInfoLog(program) ?? 'unknown link error';
      gl.deleteProgram(program);
      throw new Error(message);
    }

    this.program = program;
    this.uData = this.uniform(program, 'uData');
    this.uLut = this.uniform(program, 'uLut');
    this.uCap = this.uniform(program, 'uCap');
    this.uBands = this.uniform(program, 'uBands');
    this.uWrite = this.uniform(program, 'uWrite');

    const dataTexture = gl.createTexture();
    const lutTexture = gl.createTexture();
    const vao = gl.createVertexArray();
    if (!dataTexture || !lutTexture || !vao) {
      throw new Error('Could not allocate spectrogram textures.');
    }

    this.dataTexture = dataTexture;
    this.lutTexture = lutTexture;
    this.vao = vao;

    gl.bindVertexArray(vao);
    const buffer = gl.createBuffer();
    if (!buffer) {
      throw new Error('Could not allocate the spectrogram vertex buffer.');
    }

    this.buffer = buffer;
    gl.bindBuffer(gl.ARRAY_BUFFER, buffer);
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([
      -1, -1, 1, -1, -1, 1,
      -1, 1, 1, -1, 1, 1,
    ]), gl.STATIC_DRAW);
    gl.enableVertexAttribArray(0);
    gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 0, 0);
    gl.bindVertexArray(null);

    gl.bindTexture(gl.TEXTURE_2D, dataTexture);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);

    gl.bindTexture(gl.TEXTURE_2D, lutTexture);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
  }

  private compile(type: number, source: string): WebGLShader {
    const gl = this.gl;
    const shader = gl.createShader(type);
    if (!shader) throw new Error('Could not create a spectrogram shader.');
    gl.shaderSource(shader, source);
    gl.compileShader(shader);
    if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS)) {
      const message = gl.getShaderInfoLog(shader) ?? 'unknown compile error';
      gl.deleteShader(shader);
      throw new Error(message);
    }

    return shader;
  }

  private uniform(program: WebGLProgram, name: string): WebGLUniformLocation {
    const location = this.gl.getUniformLocation(program, name);
    if (!location) throw new Error(`Missing shader uniform ${name}.`);
    return location;
  }

  Ensure(capacity: number, bands: number) {
    if (capacity === this.capacity && bands === this.bands) {
      return;
    }

    this.capacity = capacity;
    this.bands = bands;
    this.write = capacity - 1;
    const gl = this.gl;
    gl.bindTexture(gl.TEXTURE_2D, this.dataTexture);
    gl.texImage2D(
      gl.TEXTURE_2D, 0, gl.R8, capacity, bands, 0,
      gl.RED, gl.UNSIGNED_BYTE, null,
    );
  }

  SetPalette(palette: number, lut: Uint32Array) {
    if (palette === this.palette) return;
    this.palette = palette;
    const bytes = new Uint8Array(256 * 4);
    for (let index = 0; index < 256; index++) {
      const packed = lut[index];
      bytes[index * 4] = packed & 0xff;
      bytes[index * 4 + 1] = (packed >> 8) & 0xff;
      bytes[index * 4 + 2] = (packed >> 16) & 0xff;
      bytes[index * 4 + 3] = (packed >> 24) & 0xff;
    }

    const gl = this.gl;
    gl.bindTexture(gl.TEXTURE_2D, this.lutTexture);
    gl.texImage2D(
      gl.TEXTURE_2D, 0, gl.RGBA8, 256, 1, 0,
      gl.RGBA, gl.UNSIGNED_BYTE, bytes,
    );
  }

  Clear() {
    const gl = this.gl;
    gl.bindTexture(gl.TEXTURE_2D, this.dataTexture);
    gl.texImage2D(
      gl.TEXTURE_2D, 0, gl.R8, this.capacity, this.bands, 0,
      gl.RED, gl.UNSIGNED_BYTE, new Uint8Array(this.capacity * this.bands),
    );
  }

  UploadFull(data: Uint8Array) {
    const gl = this.gl;
    const expected = this.capacity * this.bands;
    if (data.length < expected) {
      const padded = new Uint8Array(expected);
      padded.set(data);
      data = padded;
    } else if (data.length > expected) {
      data = data.subarray(0, expected);
    }

    gl.bindTexture(gl.TEXTURE_2D, this.dataTexture);
    gl.texSubImage2D(
      gl.TEXTURE_2D, 0, 0, 0, this.capacity, this.bands,
      gl.RED, gl.UNSIGNED_BYTE, data,
    );
    this.write = this.capacity - 1;
  }

  UploadColumns(data: Uint8Array, columns: number) {
    const gl = this.gl;
    gl.bindTexture(gl.TEXTURE_2D, this.dataTexture);
    const count = Math.min(columns, this.capacity);
    for (let column = 0; column < count; column++) {
      this.write = nextRingSlot(this.write, this.capacity);
      gl.texSubImage2D(
        gl.TEXTURE_2D, 0, this.write, 0, 1, this.bands,
        gl.RED, gl.UNSIGNED_BYTE, data.subarray(column * this.bands, (column + 1) * this.bands),
      );
    }
  }

  Render() {
    const gl = this.gl;
    gl.viewport(0, 0, gl.drawingBufferWidth, gl.drawingBufferHeight);
    gl.clearColor(0, 0, 0, 1);
    gl.clear(gl.COLOR_BUFFER_BIT);
    if (this.capacity <= 0 || this.bands <= 0) return;

    gl.useProgram(this.program);
    gl.bindVertexArray(this.vao);
    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D, this.dataTexture);
    gl.activeTexture(gl.TEXTURE1);
    gl.bindTexture(gl.TEXTURE_2D, this.lutTexture);
    gl.uniform1i(this.uData, 0);
    gl.uniform1i(this.uLut, 1);
    gl.uniform1i(this.uCap, this.capacity);
    gl.uniform1i(this.uBands, this.bands);
    gl.uniform1i(this.uWrite, this.write);
    gl.drawArrays(gl.TRIANGLES, 0, 6);
    gl.bindVertexArray(null);
  }

  Dispose() {
    const gl = this.gl;
    gl.deleteTexture(this.dataTexture);
    gl.deleteTexture(this.lutTexture);
    gl.deleteVertexArray(this.vao);
    gl.deleteBuffer(this.buffer);
    gl.deleteProgram(this.program);
  }
}
