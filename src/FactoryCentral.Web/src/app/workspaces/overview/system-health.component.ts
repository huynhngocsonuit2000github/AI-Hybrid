import { Component, OnInit, inject, signal } from '@angular/core';
import { ApiService } from '../../core/api.service';
import { RealtimeService } from '../../core/realtime.service';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-system-health',
  standalone: true,
  imports: [StatusBadgeComponent],
  template: `
    <div class="space-y-5">
      <div class="flex items-center justify-between">
        <div>
          <h1 class="text-lg font-semibold">System Health</h1>
          <p class="text-xs text-zinc-500">Live diagnostic status for storage, runtime agents, SignalR hub, and external integrations.</p>
        </div>
        <button type="button" (click)="load()" class="px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 hover:bg-zinc-100 dark:hover:bg-zinc-900">Check Health</button>
      </div>

      @if (overview(); as d) {
        <div class="grid grid-cols-1 md:grid-cols-2 gap-3">
          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-3">
            <div class="text-xs font-semibold uppercase tracking-wider text-zinc-500">Core Services</div>
            <div class="flex items-center justify-between text-xs"><span>SQLite WAL Database</span><fc-status-badge status="Ready" label="Connected"></fc-status-badge></div>
            <div class="flex items-center justify-between text-xs"><span>SignalR Realtime Hub</span><fc-status-badge [status]="realtime.connected() ? 'Running' : 'Warning'" [label]="realtime.connected() ? 'Connected' : 'Disconnected'"></fc-status-badge></div>
            <div class="flex items-center justify-between text-xs"><span>Execution Dispatcher</span><fc-status-badge [status]="d.queue.dispatchPaused ? 'Paused' : 'Running'" [label]="d.queue.dispatchPaused ? 'Paused' : 'Active'"></fc-status-badge></div>
          </div>

          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-3">
            <div class="text-xs font-semibold uppercase tracking-wider text-zinc-500">Execution Policies & Integrations</div>
            <div class="flex items-center justify-between text-xs"><span>Google Antigravity Headless</span><fc-status-badge [status]="d.systemHealth.agyEnabled ? 'Ok' : 'Unknown'" [label]="d.systemHealth.agyEnabled ? 'Enabled' : 'Disabled'"></fc-status-badge></div>
            <div class="flex items-center justify-between text-xs"><span>OpenAI Codex Exec</span><fc-status-badge [status]="d.systemHealth.codexEnabled ? 'Ok' : 'Unknown'" [label]="d.systemHealth.codexEnabled ? 'Enabled' : 'Disabled'"></fc-status-badge></div>
            <div class="flex items-center justify-between text-xs"><span>Jira REST Credentials</span><fc-status-badge [status]="d.systemHealth.jiraConfigured ? 'Ok' : 'Warning'" [label]="d.systemHealth.jiraConfigured ? 'Configured' : 'Not Configured'"></fc-status-badge></div>
            <div class="flex items-center justify-between text-xs"><span>n8n Runner API Key</span><fc-status-badge [status]="d.systemHealth.runnerApiKeyConfigured ? 'Ok' : 'Warning'" [label]="d.systemHealth.runnerApiKeyConfigured ? 'Configured' : 'Unset'"></fc-status-badge></div>
          </div>
        </div>
      }
    </div>
  `
})
export class SystemHealthComponent implements OnInit {
  private readonly api = inject(ApiService);
  readonly realtime = inject(RealtimeService);
  readonly overview = signal<any>(null);

  ngOnInit() {
    this.load();
  }

  async load() {
    this.overview.set(await this.api.getOverview());
  }
}
