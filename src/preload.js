const { contextBridge, ipcRenderer } = require('electron');

contextBridge.exposeInMainWorld('api', {
  getSources: () => ipcRenderer.invoke('get-sources'),
  selectSource: (id, audio) => ipcRenderer.invoke('select-source', id, audio),
  launchOptions: () => ipcRenderer.invoke('launch-options'),
  log: (...parts) => ipcRenderer.send('log', parts.map(String).join(' ')),
  // Fernsteuerung
  controlAsk: (name) => ipcRenderer.invoke('control-ask', name),
  controlEnd: () => ipcRenderer.send('control-end'),
  controlInput: (ev) => ipcRenderer.send('control-input', ev),
  onControlEndedLocal: (fn) => ipcRenderer.on('control-ended-local', () => fn()),
  answerControl: (answer) => ipcRenderer.send('control-answer', answer === 'admin' ? 'admin' : !!answer),
  // Admin-Abfragen
  secureWatch: (on) => ipcRenderer.send('secure-watch', !!on),
  adminMode: (on) => ipcRenderer.send('admin-mode', !!on),
  onSecureMode: (fn) => ipcRenderer.on('secure-mode', (_e, m) => fn(m)),
  onSecureFrame: (fn) => ipcRenderer.on('secure-frame', (_e, jpg) => fn(jpg)),
  onAdminState: (fn) => ipcRenderer.on('admin-state', (_e, s) => fn(s)),
  setShareInfo: (info) => ipcRenderer.send('share-info', info),
  setCompat: (on) => ipcRenderer.send('set-compat', !!on),
  onControlRequestUi: (fn) => ipcRenderer.on('control-request-ui', (_e, d) => fn(d)),
  onControlRequestClosed: (fn) => ipcRenderer.on('control-request-closed', () => fn()),
  cursorPos: () => ipcRenderer.invoke('cursor-pos'),
});
