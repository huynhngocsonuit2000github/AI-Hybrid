import { Injectable, signal } from '@angular/core';
import * as signalR from '@microsoft/signalr';
import { Subject } from 'rxjs';

@Injectable({ providedIn: 'root' })
export class RealtimeService {
  private connection: signalR.HubConnection | null = null;
  readonly connected = signal(false);
  readonly events$ = new Subject<{ name: string; payload: any }>();

  start() {
    if (this.connection) return;
    const xsrf = document.cookie.match(/(?:^|; )XSRF-TOKEN=([^;]*)/)?.[1];
    this.connection = new signalR.HubConnectionBuilder()
      .withUrl('/hubs/factory', {
        withCredentials: true,
        headers: xsrf ? { 'X-XSRF-TOKEN': decodeURIComponent(xsrf) } : undefined
      })
      .withAutomaticReconnect()
      .build();

    const monitored = [
      'workers.changed',
      'ai_accounts.changed',
      'requirements.changed',
      'queue.changed',
      'executions.changed',
      'deployment.changed',
      'knowledgeSync.updated',
      'system.alert'
    ];
    for (const evt of monitored) {
      this.connection.on(evt, (payload) => this.events$.next({ name: evt, payload }));
    }

    this.connection.onreconnecting(() => this.connected.set(false));
    this.connection.onreconnected(() => this.connected.set(true));
    this.connection.onclose(() => this.connected.set(false));

    this.connection.start()
      .then(() => this.connected.set(true))
      .catch(() => this.connected.set(false));
  }

  stop() {
    if (!this.connection) return;
    const conn = this.connection;
    this.connection = null;
    this.connected.set(false);
    conn.stop().catch(() => {});
  }
}
