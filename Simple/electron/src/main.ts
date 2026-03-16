// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

// src/main.ts - Electron main process

import { app, BrowserWindow, ipcMain, shell } from 'electron';
import * as path from 'path';
import * as fs from 'fs';
import { execSync } from 'child_process';

// Helper to load native modules - works in both dev and packaged modes
function loadNativeModule(moduleName: string): any {
  const isPackaged = app.isPackaged;
  const possiblePaths: string[] = [];

  if (isPackaged) {
    // Packaged: extraResource copies .node files to resources folder
    possiblePaths.push(path.join(process.resourcesPath, `${moduleName}.node`));
  } else {
    // Development: build/Release folder (relative to project root)
    // __dirname in webpack points to .webpack/main, go up to find build/Release
    possiblePaths.push(path.join(__dirname, '..', '..', 'build', 'Release', `${moduleName}.node`));
    // Also try direct path from app.getAppPath()
    possiblePaths.push(path.join(app.getAppPath(), 'build', 'Release', `${moduleName}.node`));
  }

  for (const modulePath of possiblePaths) {
    // Check if file exists using the original fs module (not ASAR-patched)
    const originalFs = (process as any)._originalFs || fs;
    if (originalFs.existsSync(modulePath)) {
      try {
        // Use process.dlopen directly to bypass ASAR resolution issues
        const moduleObj = { exports: {} };
        (process as any).dlopen(moduleObj, modulePath);
        if (!isPackaged) {
          console.log(`Loaded ${moduleName} from: ${modulePath}`);
        }
        return moduleObj.exports;
      } catch (e: any) {
        if (!isPackaged) {
          console.log(`Failed to dlopen ${modulePath}: ${e.message}`);
        }
        // Try next path
      }
    } else if (!isPackaged) {
      console.log(`File not found: ${modulePath}`);
    }
  }

  throw new Error(`Could not find native module ${moduleName}${isPackaged ? '' : '. Searched: ' + possiblePaths.join(', ')}`);
}

// Native module bindings
let server: any;
let client: any;

try {
  server = loadNativeModule('rdp_dvc_server');
} catch (e) {
  console.error('Failed to load server native module:', e);
}

try {
  client = loadNativeModule('rdp_dvc_client');
} catch (e) {
  console.error('Failed to load client native module:', e);
}

let mainWindow: BrowserWindow | null = null;

// Support auto-start when launched as an embedded LocalServer (RDP client) companion
const embeddedMode = process.argv.some(arg => {
  const a = arg.toLowerCase();
  return a === '-embedding' || a === '/embedding' || a === '--embedding';
});

// Enforce a single running instance so COM registration stays owned by one process
const singleInstanceLock = app.requestSingleInstanceLock();

if (!singleInstanceLock) {
  app.quit();
  process.exit(0);
}

app.on('second-instance', () => {
  if (mainWindow) {
    if (mainWindow.isMinimized()) {
      mainWindow.restore();
    }
    mainWindow.focus();
  } else {
    createWindow();
  }
});

declare const MAIN_WINDOW_WEBPACK_ENTRY: string;
declare const MAIN_WINDOW_PRELOAD_WEBPACK_ENTRY: string;

function createWindow() {
  mainWindow = new BrowserWindow({
    width: 800,
    height: 600,
    show: false,
    backgroundColor: '#1e1e1e',
    autoHideMenuBar: true,
    webPreferences: {
      preload: MAIN_WINDOW_PRELOAD_WEBPACK_ENTRY,
      nodeIntegration: false,
      contextIsolation: true,
      
      // Small-but-nice hardening:
      sandbox: true,              // Reduces renderer blast radius
      enableRemoteModule: false,  // Legacy footgun (mostly historical, but harmless to set)
      webSecurity: true,          // Default true; set explicitly for samples
    },
    title: 'RDP DVC Plugin - Electron Sample',
  });

  // Show window only when ready to avoid white flashes on Windows
  mainWindow.once('ready-to-show', () => mainWindow?.show());

  // Block unexpected navigations and window.open calls; open external URLs in the default browser instead.
  mainWindow.webContents.on('will-navigate', (event, url) => {
    if (!url.startsWith('file://')) {
      event.preventDefault();
      shell.openExternal(url);
    }
  });

  mainWindow.webContents.setWindowOpenHandler(({ url }) => {
    if (!url.startsWith('file://')) {
      shell.openExternal(url);
    }
    return { action: 'deny' };
  });

  mainWindow.loadURL(MAIN_WINDOW_WEBPACK_ENTRY);

  // Open DevTools in development
  if (process.env.NODE_ENV === 'development') {
    mainWindow.webContents.openDevTools();
  }

  mainWindow.on('closed', () => {
    mainWindow = null;
  });
}

app.whenReady().then(() => {
  if (process.platform === 'win32') {
    app.setAppUserModelId('com.microsoft.rdp-dvc-sample-electron');
  }

  createWindow();

  // Auto-start client when launched with -embedded or /embedded (matches RDP client LocalServer flow)
  if (embeddedMode) {
    const result = startClientAddon();
    if (!result.success) {
      console.error('Auto-start client failed:', result.error);
    }
  }

  app.on('activate', () => {
    if (BrowserWindow.getAllWindows().length === 0) {
      createWindow();
    }
  });
});

app.on('window-all-closed', () => {
  // Stop both server and client if running
  try {
    if (server?.isRunning?.()) {
      server.stop();
    }
  } catch (e) { /* ignore */ }

  try {
    if (client?.isRunning?.()) {
      client.stop();
    }
  } catch (e) { /* ignore */ }

  if (process.platform !== 'darwin') {
    app.quit();
  }
});

// IPC handlers for server
ipcMain.handle('server:start', async (_, options: { useFileHandle?: boolean }) => {
  if (!server) {
    return { success: false, error: 'Server native module not loaded' };
  }

  try {
    server.start({
      useFileHandle: options?.useFileHandle ?? false,
      onLog: (msg: string) => {
        mainWindow?.webContents.send('server:log', msg);
      },
      onMessage: (msg: { sequence: number; ticks: bigint; payloadSize: number }) => {
        mainWindow?.webContents.send('server:message', {
          sequence: msg.sequence,
          ticks: msg.ticks.toString(),
          payloadSize: msg.payloadSize,
        });
      },
    });
    return { success: true };
  } catch (e: any) {
    return { success: false, error: e.message };
  }
});

ipcMain.handle('server:stop', async () => {
  if (!server) {
    return { success: false, error: 'Server native module not loaded' };
  }

  try {
    server.stop();
    return { success: true };
  } catch (e: any) {
    return { success: false, error: e.message };
  }
});

ipcMain.handle('server:isRunning', async () => {
  return server?.isRunning?.() ?? false;
});

// Shared helper to start the client addon with renderer wiring
function startClientAddon(): { success: boolean; error?: string } {
  if (!client) {
    return { success: false, error: 'Client native module not loaded' };
  }

  try {
    client.start({
      onLog: (msg: string) => {
        mainWindow?.webContents.send('client:log', msg);
      },
      onMessage: (msg: { sequence: number; ticks: bigint; payloadSize: number }) => {
        mainWindow?.webContents.send('client:message', {
          sequence: msg.sequence,
          ticks: msg.ticks.toString(),
          payloadSize: msg.payloadSize,
        });
      },
    });
    return { success: true };
  } catch (e: any) {
    return { success: false, error: e.message };
  }
}

// IPC handlers for client
ipcMain.handle('client:start', async () => {
  return startClientAddon();
});

ipcMain.handle('client:stop', async () => {
  if (!client) {
    return { success: false, error: 'Client native module not loaded' };
  }

  try {
    client.stop();
    return { success: true };
  } catch (e: any) {
    return { success: false, error: e.message };
  }
});

ipcMain.handle('client:isRunning', async () => {
  return client?.isRunning?.() ?? false;
});

ipcMain.handle('client:getClsid', async () => {
  return client?.getClsid?.() ?? '';
});

// Registry helper functions
function escapeForPowerShell(str: string): string {
  return str.replace(/'/g, "''");
}

// Register the plugin in HKCU (no admin required)
ipcMain.handle('client:register', async () => {
  const clsid = client?.getClsid?.() ?? '';
  if (!clsid) {
    return { success: false, error: 'Client module not loaded or CLSID not available' };
  }

  const exePath = process.execPath;
  const escapedExePath = escapeForPowerShell(exePath);

  // PowerShell commands to register the plugin
    const psCommands = [
      // Create CLSID registry key
      `New-Item -Path 'HKCU:\\Software\\Classes\\CLSID\\${clsid}' -Force | Out-Null`,
      `Set-ItemProperty -Path 'HKCU:\\Software\\Classes\\CLSID\\${clsid}' -Name '(Default)' -Value 'RDP DVC Plugin (Electron)'`,
      // Create LocalServer32 subkey
      `New-Item -Path 'HKCU:\\Software\\Classes\\CLSID\\${clsid}\\LocalServer32' -Force | Out-Null`,
      `Set-ItemProperty -Path 'HKCU:\\Software\\Classes\\CLSID\\${clsid}\\LocalServer32' -Name '(Default)' -Value '${escapedExePath}'`,
      // Register with Terminal Services (aligns with native/cpp SampleRdpSimplePlugin key)
      `New-Item -Path 'HKCU:\\Software\\Microsoft\\Terminal Server Client\\Default\\AddIns\\SampleRdpSimplePlugin' -Force | Out-Null`,
      `Set-ItemProperty -Path 'HKCU:\\Software\\Microsoft\\Terminal Server Client\\Default\\AddIns\\SampleRdpSimplePlugin' -Name 'Name' -Value '${clsid}'`,
  ];

  try {
    const script = psCommands.join('; ');
    execSync(`powershell -NoProfile -Command "${script}"`, { 
      encoding: 'utf8',
      windowsHide: true 
    });
    return { success: true };
  } catch (e: any) {
    return { success: false, error: e.message };
  }
});

// Unregister the plugin from HKCU
ipcMain.handle('client:unregister', async () => {
  const clsid = client?.getClsid?.() ?? '';
  if (!clsid) {
    return { success: false, error: 'Client module not loaded or CLSID not available' };
  }

  // PowerShell commands to unregister the plugin
  const psCommands = [
    // Remove Terminal Services AddIn registration
      `Remove-Item -Path 'HKCU:\\Software\\Microsoft\\Terminal Server Client\\Default\\AddIns\\SampleRdpSimplePlugin' -Recurse -Force -ErrorAction SilentlyContinue`,
    // Remove CLSID registration
    `Remove-Item -Path 'HKCU:\\Software\\Classes\\CLSID\\${clsid}' -Recurse -Force -ErrorAction SilentlyContinue`,
  ];

  try {
    const script = psCommands.join('; ');
    execSync(`powershell -NoProfile -Command "${script}"`, { 
      encoding: 'utf8',
      windowsHide: true 
    });
    return { success: true };
  } catch (e: any) {
    return { success: false, error: e.message };
  }
});
