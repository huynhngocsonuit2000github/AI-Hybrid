import { Component, OnInit, inject, signal } from '@angular/core';
import { ApiService } from '../../core/api.service';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-settings-general',
  standalone: true,
  imports: [StatusBadgeComponent],
  template: `
    <div class="space-y-4">
      <div>
        <h1 class="text-lg font-semibold">General Settings</h1>
        <p class="text-xs text-zinc-500">Global execution policies, worker image defaults, and scheduler controls.</p>
      </div>

      @if (settings(); as s) {
        <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-3 text-xs max-w-xl">
          <div class="flex items-center justify-between">
            <div>
              <div class="font-medium">Execution Queue Dispatch</div>
              <div class="text-zinc-500">Pause or resume dispatching queued executions to worker pool</div>
            </div>
            <button type="button" (click)="togglePause(!s.general.dispatchPaused)"
                    class="px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">
              {{ s.general.dispatchPaused ? 'Resume' : 'Pause' }}
            </button>
          </div>
          <div class="border-t border-zinc-200 dark:border-zinc-800 pt-3 flex justify-between">
            <span class="text-zinc-500">Max Orchestrator Concurrency</span>
            <span class="font-mono">{{ s.general.maxConcurrency }}</span>
          </div>
          <div class="flex justify-between">
            <span class="text-zinc-500">Default Worker Image</span>
            <span class="font-mono">{{ s.general.workerImage }}</span>
          </div>
          <div class="flex justify-between">
            <span class="text-zinc-500">AGY Headless Execution Policy</span>
            <fc-status-badge [status]="s.general.agyEnabled ? 'Ok' : 'Unknown'" [label]="s.general.agyEnabled ? 'Enabled' : 'Disabled'"></fc-status-badge>
          </div>
          <div class="flex justify-between">
            <span class="text-zinc-500">Codex Execution Policy</span>
            <fc-status-badge [status]="s.general.codexEnabled ? 'Ok' : 'Unknown'" [label]="s.general.codexEnabled ? 'Enabled' : 'Disabled'"></fc-status-badge>
          </div>
        </div>
      }
    </div>
  `
})
export class SettingsGeneralComponent implements OnInit {
  private readonly api = inject(ApiService);
  readonly settings = signal<any>(null);

  ngOnInit() { this.load(); }
  async load() { this.settings.set(await this.api.getSettings()); }
  async togglePause(paused: boolean) {
    await this.api.updateGeneralSettings(paused);
    await this.load();
  }
}
