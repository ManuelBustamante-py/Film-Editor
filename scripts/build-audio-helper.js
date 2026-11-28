'use strict';
// Compila el ayudante de audio de Windows (src/native/fotograma-audio.cs) en vendor/audio con el
// compilador de C# que trae .NET Framework 4 (incluido en Windows 10 y 11).
const path = require('path');
const { compile } = require('../src/audio-helper');

const out = path.join(__dirname, '..', 'vendor', 'audio', 'fotograma-audio.exe');
try {
  compile(out);
  console.log(`Ayudante de audio compilado: ${out}`);
} catch (e) {
  console.error(e.message);
  process.exit(1);
}
