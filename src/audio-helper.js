'use strict';
/*
 * Sonido del PC sin Voicemeeter: un ayudante nativo (src/native/fotograma-audio.cs, WASAPI)
 * captura una salida de audio (lo que suena por los altavoces o cascos) o un programa suelto
 * (el juego, Spotify, Discord…) y lo entrega a FFmpeg por un tubo con nombre.
 */
const { spawn, spawnSync } = require('child_process');
const crypto = require('crypto');
const fs = require('fs');
const os = require('os');
const path = require('path');

const SRC = path.join(__dirname, 'native', 'fotograma-audio.cs');
const CSC = ['Framework64', 'Framework'].map((f) => path.join(process.env.WINDIR || 'C:\\Windows', 'Microsoft.NET', f, 'v4.0.30319', 'csc.exe'));

function compile(out) {
  const csc = CSC.find((p) => fs.existsSync(p));
  if (!csc) throw new Error('No se encontró el compilador de .NET Framework 4 (csc.exe).');
  fs.mkdirSync(path.dirname(out), { recursive: true });
  // El código puede estar dentro del .asar: csc necesita un archivo real.
  const tmp = path.join(os.tmpdir(), `fotograma-audio-${process.pid}.cs`);
  fs.writeFileSync(tmp, fs.readFileSync(SRC));
  const r = spawnSync(csc, ['/nologo', '/optimize+', '/platform:anycpu', '/target:exe', `/out:${out}`, tmp], { windowsHide: true, encoding: 'utf8' });
  fs.rmSync(tmp, { force: true });
  if (r.status !== 0 || !fs.existsSync(out)) throw new Error(`No se pudo compilar el ayudante de audio.\n${(r.stdout || '') + (r.stderr || '')}`.trim());
  return out;
}

let exe = null;
function exePath() {
  if (exe && fs.existsSync(exe)) return exe;
  const dirs = [process.resourcesPath && path.join(process.resourcesPath, 'audio'), path.join(__dirname, '..', 'vendor', 'audio')];
  for (const d of dirs) if (d && fs.existsSync(path.join(d, 'fotograma-audio.exe'))) return (exe = path.join(d, 'fotograma-audio.exe'));
  // Último recurso: se compila en la carpeta temporal (csc viene con Windows).
  const tmp = path.join(os.tmpdir(), 'fotograma-audio', 'fotograma-audio.exe');
  if (!fs.existsSync(tmp)) compile(tmp);
  return (exe = tmp);
}

const available = () => process.platform === 'win32';

// Salidas de audio y programas con sesión de audio.
async function list() {
  if (!available()) return { outputs: [], apps: [], build: 0 };
  return new Promise((resolve, reject) => {
    let p;
    try { p = spawn(exePath(), ['list'], { windowsHide: true }); } catch (e) { reject(e); return; }
    let out = '', err = '';
    const t = setTimeout(() => p.kill(), 8000);
    p.stdout.on('data', (d) => (out += d));
    p.stderr.on('data', (d) => (err += d));
    p.on('error', (e) => { clearTimeout(t); reject(e); });
    p.on('close', () => {
      clearTimeout(t);
      try { resolve(JSON.parse(out)); } catch { reject(new Error(err.trim() || 'No se pudo leer el audio de Windows.')); }
    });
  });
}

// Destino del ayudante para una fuente del mezclador.
const targetOf = (a) => (a.kind === 'app' ? `app:${a.target}` : `out:${a.target || 'default'}`);
const isLoopback = (a) => a && (a.kind === 'out' || a.kind === 'app');

/**
 * Arranca la captura de una fuente y espera a que su tubo exista.
 * Devuelve { child, pipe } — FFmpeg lee de «pipe» como PCM s16le 48 kHz estéreo.
 */
function startCapture(a, onError) {
  return new Promise((resolve, reject) => {
    const name = `fotograma-${process.pid}-${crypto.randomBytes(4).toString('hex')}`;
    let child;
    try { child = spawn(exePath(), ['capture', targetOf(a), name], { windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] }); } catch (e) { reject(e); return; }
    let out = '', ready = false;
    const t = setTimeout(() => { if (!ready) { try { child.kill(); } catch { /* ignorar */ } reject(new Error('El ayudante de audio no respondió.')); } }, 8000);
    child.stdout.on('data', (d) => {
      out += d;
      if (!ready && /READY/.test(out)) { ready = true; clearTimeout(t); resolve({ child, pipe: `\\\\.\\pipe\\${name}` }); }
    });
    child.stderr.on('data', (d) => {
      for (const line of String(d).split(/\r?\n/)) {
        const m = /^ERROR (.+)/.exec(line.trim());
        if (m && onError) onError(m[1]);
      }
    });
    child.on('error', (e) => { clearTimeout(t); if (!ready) reject(e); });
    child.on('close', () => { clearTimeout(t); if (!ready) reject(new Error('El ayudante de audio se cerró al iniciar.')); });
  });
}

/**
 * Medidores de varias fuentes del PC: onLevels(ms, [pico 0..1, ...]) cada 50 ms.
 * Devuelve una función para pararlos.
 */
function meter(sources, onLevels) {
  if (!available() || !sources.length) return () => {};
  let child;
  try { child = spawn(exePath(), ['meter', ...sources.map(targetOf)], { windowsHide: true }); } catch { return () => {}; }
  let buf = '';
  child.stdout.on('data', (d) => {
    buf += d;
    let i;
    while ((i = buf.indexOf('\n')) >= 0) {
      const line = buf.slice(0, i).trim();
      buf = buf.slice(i + 1);
      const parts = line.split(' ');
      if (parts[0] === 'M') onLevels(Number(parts[1]), parts.slice(2).map(Number));
    }
  });
  child.on('error', () => {});
  return () => { try { child.stdin.end(); child.kill(); } catch { /* ignorar */ } };
}

module.exports = { compile, exePath, available, list, startCapture, meter, targetOf, isLoopback };
