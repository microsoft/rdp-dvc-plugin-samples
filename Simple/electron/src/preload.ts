// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

// src/preload.ts - Electron preload script (context bridge)

import { contextBridge, ipcRenderer } from 'electron';

// Expose a safe API to the renderer process
contextBridge.exposeInMainWorld('api', {
  // Server API
  server: {
    start: (options?: { useFileHandle?: boolean }) => 
      ipcRenderer.invoke('server:start', options ?? {}),
    stop: () => ipcRenderer.invoke('server:stop'),
    isRunning: () => ipcRenderer.invoke('server:isRunning'),
    onLog: (callback: (msg: string) => void) => {
      const handler = (_: any, msg: string) => callback(msg);
      ipcRenderer.on('server:log', handler);
      return () => ipcRenderer.removeListener('server:log', handler);
    },
    onMessage: (callback: (msg: { sequence: number; ticks: string; payloadSize: number }) => void) => {
      const handler = (_: any, msg: { sequence: number; ticks: string; payloadSize: number }) => callback(msg);
      ipcRenderer.on('server:message', handler);
      return () => ipcRenderer.removeListener('server:message', handler);
    },
  },

  // Client API
  client: {
    start: () => ipcRenderer.invoke('client:start'),
    stop: () => ipcRenderer.invoke('client:stop'),
    isRunning: () => ipcRenderer.invoke('client:isRunning'),
    getClsid: () => ipcRenderer.invoke('client:getClsid'),
    register: () => ipcRenderer.invoke('client:register'),
    unregister: () => ipcRenderer.invoke('client:unregister'),
    onLog: (callback: (msg: string) => void) => {
      const handler = (_: any, msg: string) => callback(msg);
      ipcRenderer.on('client:log', handler);
      return () => ipcRenderer.removeListener('client:log', handler);
    },
    onMessage: (callback: (msg: { sequence: number; ticks: string; payloadSize: number }) => void) => {
      const handler = (_: any, msg: { sequence: number; ticks: string; payloadSize: number }) => callback(msg);
      ipcRenderer.on('client:message', handler);
      return () => ipcRenderer.removeListener('client:message', handler);
    },
  },
});

// Type declaration for renderer
declare global {
  interface Window {
    api: {
      server: {
        start: (options?: { useFileHandle?: boolean }) => Promise<{ success: boolean; error?: string }>;
        stop: () => Promise<{ success: boolean; error?: string }>;
        isRunning: () => Promise<boolean>;
        onLog: (callback: (msg: string) => void) => () => void;
        onMessage: (callback: (msg: { sequence: number; ticks: string; payloadSize: number }) => void) => () => void;
      };
      client: {
        start: () => Promise<{ success: boolean; error?: string }>;
        stop: () => Promise<{ success: boolean; error?: string }>;
        isRunning: () => Promise<boolean>;
        getClsid: () => Promise<string>;
        register: () => Promise<{ success: boolean; error?: string }>;
        unregister: () => Promise<{ success: boolean; error?: string }>;
        onLog: (callback: (msg: string) => void) => () => void;
        onMessage: (callback: (msg: { sequence: number; ticks: string; payloadSize: number }) => void) => () => void;
      };
    };
  }
}
