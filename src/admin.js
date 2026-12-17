'use strict';
// Verbindung zum Admin-Helfer (native/ScreenLinkAdmin.cs). Solange er läuft, gehen alle
// Eingaben über ihn, damit auch Admin-Abfragen (UAC) und Admin-Fenster bedienbar sind.
const { app } = require('electron');
const { spawn } = require('child_process');
const { EventEmitter } = require('events');
const crypto = require('crypto');
const net = require('net');
const path = require('path');
const input = require('./input');

const exe = app.isPackaged
  ? path.join(process.resourcesPath, 'ScreenLinkAdmin.exe')
  : path.join(__dirname, '..', 'native', 'ScreenLinkAdmin.exe');
const MAX_MSG = 16 * 1024 * 1024;

class Admin extends EventEmitter {
  constructor() { super(); this.run = null; }

  get ready() { return !!(this.run && this.run.socket); }
  get state() { return this.ready ? this.run.state : null; }

  // Rückgabe: 'ok' | 'denied' | 'failed'. test: ohne Adminrechte, zeigt den normalen Desktop.
  start(test = false) {
    if (this.run) return this.run.promise;
    const run = { socket: null, state: 'normal', server: null, timer: null };
    this.run = run;
    run.promise = new Promise((resolve) => {
      run.finish = (result) => {
        clearTimeout(run.timer);
        if (run.server) { run.server.close(); run.server = null; }
        if (result !== 'ok' && this.run === run) this.run = null;
        resolve(result);
      };
    });
    const pipe = 'screenlink-' + crypto.randomBytes(16).toString('hex');
    const token = crypto.randomBytes(24).toString('hex');
    run.server = net.createServer((s) => this._accept(run, s, token));
    run.server.on('error', (e) => { console.error('Admin-Pipe', e); run.finish('failed'); });
    run.server.listen('\\\\.\\pipe\\' + pipe, () => {
      const args = test ? ['worker', pipe, token, 'test'] : ['launch', pipe, token];
      const p = spawn(exe, args, { windowsHide: true, stdio: 'ignore' });
      p.on('error', (e) => { console.error('Admin-Helfer', e); run.finish('failed'); });
      p.on('exit', (code) => {
        if (run.socket) return;
        console.log('Admin-Helfer Start, Code', code);
        if (code === 2) run.finish('denied');
        else if (code !== 0) run.finish('failed');
        else run.timer = setTimeout(() => run.finish('failed'), 30000);
      });
    });
    return run.promise;
  }

  _accept(run, s, token) {
    let buf = Buffer.alloc(0);
    let trusted = false;
    const want = Buffer.from(token);
    s.on('error', () => {});
    s.on('data', (d) => {
      buf = buf.length ? Buffer.concat([buf, d]) : d;
      while (buf.length >= 5) {
        const len = buf.readUInt32LE(1);
        if (len > (trusted ? MAX_MSG : 128)) return s.destroy();
        if (buf.length < 5 + len) return;
        const type = String.fromCharCode(buf[0]);
        const data = buf.subarray(5, 5 + len);
        buf = buf.subarray(5 + len);
        if (!trusted) {
          if (type !== 'H' || data.length !== want.length || !crypto.timingSafeEqual(data, want) || run.socket || this.run !== run) return s.destroy();
          trusted = true;
          run.socket = s;
          run.finish('ok');
          this.emit('ready');
        } else if (this.run !== run) {
          return s.destroy();
        } else if (type === 'S') {
          run.state = data.toString('ascii');
          this.emit('state', run.state);
        } else if (type === 'F') {
          this.emit('frame', data);
        } else if (type === 'X') {
          this.emit('stop-hotkey');
        }
      }
    });
    s.on('close', () => {
      if (run.socket !== s) return;
      run.socket = null;
      if (this.run === run) { this.run = null; this.emit('closed'); }
    });
  }

  stop() {
    const run = this.run;
    if (!run) return;
    this.run = null;
    run.finish('failed');
    if (run.socket) run.socket.end(); // der Helfer beendet sich und räumt den Dienst ab
    this.emit('closed');
  }

  _send(type, data) {
    if (!this.ready) return 0;
    const head = Buffer.alloc(5);
    head.write(type, 0, 'ascii');
    head.writeUInt32LE(data.length, 1);
    this.run.socket.write(Buffer.concat([head, data]));
    return 1;
  }

  // nx/ny: Position 0..1 im gezeigten Bild (auf dem UAC-Desktop zählt der Hauptmonitor)
  moveTo(x, y, nx, ny) {
    const b = Buffer.alloc(24);
    b.writeInt32LE(Math.round(x), 0);
    b.writeInt32LE(Math.round(y), 4);
    b.writeDoubleLE(nx, 8);
    b.writeDoubleLE(ny, 16);
    return this._send('M', b);
  }

  _mouse([flags, data]) {
    const b = Buffer.alloc(8);
    b.writeUInt32LE(flags, 0);
    b.writeInt32LE(data, 4);
    return this._send('B', b);
  }

  mouseButton(button, up) {
    const p = input.buttonParams(button, up);
    return p ? this._mouse(p) : 0;
  }

  wheel(dy, dx) {
    if (dy) this._mouse([input.WHEEL, Math.round(dy)]);
    if (dx) this._mouse([input.HWHEEL, Math.round(dx)]);
  }

  sendKey(code, up) {
    const p = input.keyParams(code, up);
    if (!p) return 0;
    const b = Buffer.alloc(6);
    b.writeUInt16LE(p[0], 0);
    b.writeUInt32LE(p[1], 2);
    return this._send('K', b);
  }
}

module.exports = new Admin();
