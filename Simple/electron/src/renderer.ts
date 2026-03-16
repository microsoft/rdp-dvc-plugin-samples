// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

// src/renderer.ts - Electron renderer process

import './styles.css';

// UI elements
const serverStatus = document.getElementById('server-status') as HTMLSpanElement;
const clientStatus = document.getElementById('client-status') as HTMLSpanElement;
const serverLog = document.getElementById('server-log') as HTMLDivElement;
const clientLog = document.getElementById('client-log') as HTMLDivElement;

const serverStartBtn = document.getElementById('server-start') as HTMLButtonElement;
const serverStopBtn = document.getElementById('server-stop') as HTMLButtonElement;
const serverModeSelect = document.getElementById('server-mode') as HTMLSelectElement;

const clientStartBtn = document.getElementById('client-start') as HTMLButtonElement;
const clientStopBtn = document.getElementById('client-stop') as HTMLButtonElement;
const clientRegisterBtn = document.getElementById('client-register') as HTMLButtonElement;
const clientUnregisterBtn = document.getElementById('client-unregister') as HTMLButtonElement;

// State
let serverRunning = false;
let clientRunning = false;

// Helper to add log entry
function addLog(container: HTMLDivElement, msg: string) {
  const timestamp = new Date().toLocaleTimeString();
  const entry = document.createElement('div');
  entry.className = 'log-entry';

  const time = document.createElement('span');
  time.className = 'log-time';
  time.textContent = `[${timestamp}] `;

  const text = document.createElement('span');
  text.textContent = msg;

  entry.append(time, text);
  container.appendChild(entry);
  container.scrollTop = container.scrollHeight;

  // Limit log entries
  while (container.children.length > 500) {
    container.removeChild(container.firstChild!);
  }
}

function updateServerUI() {
  serverStatus.textContent = serverRunning ? 'Running' : 'Stopped';
  serverStatus.className = `status ${serverRunning ? 'running' : 'stopped'}`;
  serverStartBtn.disabled = serverRunning;
  serverStopBtn.disabled = !serverRunning;
  serverModeSelect.disabled = serverRunning;
}

function updateClientUI() {
  clientStatus.textContent = clientRunning ? 'Running' : 'Stopped';
  clientStatus.className = `status ${clientRunning ? 'running' : 'stopped'}`;
  clientStartBtn.disabled = clientRunning;
  clientStopBtn.disabled = !clientRunning;
}

// Server event handlers
serverStartBtn.addEventListener('click', async () => {
  const useFileHandle = serverModeSelect.value === 'filehandle';
  addLog(serverLog, `Starting server (mode: ${serverModeSelect.value})...`);
  
  const result = await window.api.server.start({ useFileHandle });
  if (result.success) {
    serverRunning = true;
    addLog(serverLog, 'Server started');
  } else {
    addLog(serverLog, `Failed to start server: ${result.error}`);
  }
  updateServerUI();
});

serverStopBtn.addEventListener('click', async () => {
  addLog(serverLog, 'Stopping server...');
  const result = await window.api.server.stop();
  if (result.success) {
    serverRunning = false;
    addLog(serverLog, 'Server stopped');
  } else {
    addLog(serverLog, `Failed to stop server: ${result.error}`);
  }
  updateServerUI();
});

// Client event handlers
clientStartBtn.addEventListener('click', async () => {
  addLog(clientLog, 'Starting client (COM LocalServer)...');
  
  const result = await window.api.client.start();
  if (result.success) {
    clientRunning = true;
    addLog(clientLog, 'Client COM server started');
    addLog(clientLog, 'Waiting for the RDP client to activate plugin...');
  } else {
    addLog(clientLog, `Failed to start client: ${result.error}`);
  }
  updateClientUI();
});

clientStopBtn.addEventListener('click', async () => {
  addLog(clientLog, 'Stopping client...');
  const result = await window.api.client.stop();
  if (result.success) {
    clientRunning = false;
    addLog(clientLog, 'Client stopped');
  } else {
    addLog(clientLog, `Failed to stop client: ${result.error}`);
  }
  updateClientUI();
});

clientRegisterBtn.addEventListener('click', async () => {
  addLog(clientLog, 'Registering plugin...');
  const result = await window.api.client.register();
  if (result.success) {
    addLog(clientLog, '✅ Plugin registered successfully');
  } else {
    addLog(clientLog, `❌ Failed to register: ${result.error}`);
  }
});

clientUnregisterBtn.addEventListener('click', async () => {
  addLog(clientLog, 'Unregistering plugin...');
  const result = await window.api.client.unregister();
  if (result.success) {
    addLog(clientLog, '✅ Plugin unregistered successfully');
  } else {
    addLog(clientLog, `❌ Failed to unregister: ${result.error}`);
  }
});

// Subscribe to log events
window.api.server.onLog((msg) => {
  addLog(serverLog, msg);
});

window.api.server.onMessage((msg) => {
  addLog(serverLog, `📨 Message: seq=${msg.sequence}, payload=${msg.payloadSize} bytes`);
});

window.api.client.onLog((msg) => {
  addLog(clientLog, msg);
});

window.api.client.onMessage((msg) => {
  addLog(clientLog, `📨 Message: seq=${msg.sequence}, payload=${msg.payloadSize} bytes`);
});

// Initialize UI
async function init() {
  serverRunning = await window.api.server.isRunning();
  clientRunning = await window.api.client.isRunning();
  updateServerUI();
  updateClientUI();
  
  addLog(serverLog, 'Ready. Click "Start" to begin.');
  addLog(clientLog, 'Ready. Register plugin, then click "Start".');
}

init();
