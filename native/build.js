// Übersetzt den Admin-Helfer mit dem in Windows enthaltenen C#-Compiler.
const { execFileSync } = require('child_process');
const path = require('path');
const csc = path.join(process.env.WINDIR || 'C:\\Windows', 'Microsoft.NET', 'Framework64', 'v4.0.30319', 'csc.exe');
execFileSync(csc, ['/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/codepage:65001',
  '/r:System.ServiceProcess.dll', '/r:System.Drawing.dll',
  '/out:' + path.join(__dirname, 'ScreenLinkAdmin.exe'), path.join(__dirname, 'ScreenLinkAdmin.cs')], { stdio: 'inherit' });
console.log('ScreenLinkAdmin.exe gebaut');
