// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

// Type declarations for native modules
// Server addon types
declare module '*rdp_dvc_server.node' {
  interface ServerOptions {
    useFileHandle?: boolean;
    onLog: (msg: string) => void;
    onMessage: (msg: { sequence: number; ticks: bigint; payloadSize: number }) => void;
  }

  export function start(options: ServerOptions): boolean;
  export function stop(): boolean;
  export function isRunning(): boolean;
}

// Client addon types
declare module '*rdp_dvc_client.node' {
  interface ClientOptions {
    onLog: (msg: string) => void;
    onMessage: (msg: { sequence: number; ticks: bigint; payloadSize: number }) => void;
  }

  export function start(options: ClientOptions): boolean;
  export function stop(): boolean;
  export function isRunning(): boolean;
  export function getClsid(): string;
}
