import { Component, OnDestroy, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Subscription } from 'rxjs';
import { ApiService } from '../../core/api.service';
import { RealtimeService } from '../../core/realtime.service';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-settings-general',
  standalone: true,
  imports: [FormsModule, StatusBadgeComponent],
  template: `
    <div class="space-y-4 max-w-2xl">
      <div>
        <h1 class="text-lg font-semibold">General Settings</h1>
        <p class="text-xs text-zinc-500">Global execution and automation policies</p>
      </div>

      @if (error()) {
        <div class="px-3.5 py-2 rounded-lg border border-rose-300 dark:border-rose-900 bg-rose-50 dark:bg-rose-950/30 text-rose-800 dark:text-rose-300 text-xs flex items-center justify-between">
          <span>{{ error() }}</span>
          <button type="button" (click)="error.set('')" class="opacity-60 hover:opacity-100">✕</button>
        </div>
      }

      @if (settings(); as s) {
        <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-5 text-xs">
          <!-- Current Automation Mode -->
          <div class="flex flex-wrap items-center justify-between gap-3 pb-3 border-b border-zinc-200 dark:border-zinc-800">
            <div>
              <div class="text-[11px] font-semibold uppercase tracking-wider text-zinc-500">Current Automation Mode</div>
              <div class="text-zinc-600 dark:text-zinc-400 mt-0.5">{{ s.general.automationModeDetail }}</div>
            </div>
            <fc-status-badge [status]="modeBadgeStatus(s.general)" [label]="s.general.automationMode || 'Manual Workflow'"></fc-status-badge>
          </div>

          <!-- Automation Policies -->
          <div class="space-y-3">
            <h2 class="text-sm font-semibold text-zinc-900 dark:text-zinc-100">Automation Policies</h2>

            <div class="flex items-center justify-between gap-4 pt-1">
              <div>
                <div class="font-medium text-zinc-900 dark:text-zinc-100">Auto Sync Approved Requirements</div>
                <div class="text-zinc-500">Automatically validate and create Jira tickets from approved GitHub requirements.</div>
              </div>
              <button type="button"
                      role="switch"
                      [attr.aria-checked]="!!s.general.autoSyncApprovedRequirements"
                      aria-label="Toggle Auto Sync Approved Requirements"
                      [disabled]="saving()"
                      (click)="toggleAutoSync(!s.general.autoSyncApprovedRequirements)"
                      class="relative inline-flex h-6 w-11 shrink-0 cursor-pointer rounded-full border-2 border-transparent transition-colors duration-200 ease-in-out focus:outline-none disabled:opacity-50"
                      [class]="s.general.autoSyncApprovedRequirements ? 'bg-emerald-600' : 'bg-zinc-300 dark:bg-zinc-700'">
                <span class="pointer-events-none inline-block h-5 w-5 transform rounded-full bg-white shadow transition duration-200 ease-in-out"
                      [class]="s.general.autoSyncApprovedRequirements ? 'translate-x-5' : 'translate-x-0'"></span>
              </button>
            </div>

            <div class="border-t border-zinc-200 dark:border-zinc-800 pt-3 flex items-center justify-between gap-4">
              <div>
                <div class="font-medium text-zinc-900 dark:text-zinc-100">Auto Mark Ready for AI</div>
                <div class="text-zinc-500">Automatically apply the configured Ready for AI label to eligible Jira tickets.</div>
              </div>
              <button type="button"
                      role="switch"
                      [attr.aria-checked]="!!s.general.autoMarkReadyForAi"
                      aria-label="Toggle Auto Mark Ready for AI"
                      [disabled]="saving()"
                      (click)="toggleAutoReady(!s.general.autoMarkReadyForAi)"
                      class="relative inline-flex h-6 w-11 shrink-0 cursor-pointer rounded-full border-2 border-transparent transition-colors duration-200 ease-in-out focus:outline-none disabled:opacity-50"
                      [class]="s.general.autoMarkReadyForAi ? 'bg-emerald-600' : 'bg-zinc-300 dark:bg-zinc-700'">
                <span class="pointer-events-none inline-block h-5 w-5 transform rounded-full bg-white shadow transition duration-200 ease-in-out"
                      [class]="s.general.autoMarkReadyForAi ? 'translate-x-5' : 'translate-x-0'"></span>
              </button>
            </div>

            <div class="border-t border-zinc-200 dark:border-zinc-800 pt-3 flex items-center justify-between gap-4">
              <div>
                <div class="font-medium text-zinc-900 dark:text-zinc-100">Auto Approve Deployments</div>
                <div class="text-zinc-500">Automatically approve deployment plans and deploy authorized targets without waiting for manual approval.</div>
              </div>
              <button type="button"
                      role="switch"
                      [attr.aria-checked]="!!s.general.autoApproveDeployments"
                      aria-label="Toggle Auto Approve Deployments"
                      [disabled]="saving()"
                      (click)="toggleAutoApproveDeployments(!s.general.autoApproveDeployments)"
                      class="relative inline-flex h-6 w-11 shrink-0 cursor-pointer rounded-full border-2 border-transparent transition-colors duration-200 ease-in-out focus:outline-none disabled:opacity-50"
                      [class]="s.general.autoApproveDeployments ? 'bg-emerald-600' : 'bg-zinc-300 dark:bg-zinc-700'">
                <span class="pointer-events-none inline-block h-5 w-5 transform rounded-full bg-white shadow transition duration-200 ease-in-out"
                      [class]="s.general.autoApproveDeployments ? 'translate-x-5' : 'translate-x-0'"></span>
              </button>
            </div>
          </div>

          <!-- Execution Settings -->
          <div class="border-t border-zinc-200 dark:border-zinc-800 pt-4 space-y-3">
            <h2 class="text-sm font-semibold text-zinc-900 dark:text-zinc-100">Execution Settings</h2>

            <div class="flex items-center justify-between gap-4">
              <div>
                <div class="font-medium text-zinc-900 dark:text-zinc-100">Execution Queue Dispatch</div>
                <div class="text-zinc-500">Automatically assign eligible tickets to available workers. Pausing does not interrupt active jobs.</div>
              </div>
              <button type="button"
                      role="switch"
                      [attr.aria-checked]="!s.general.dispatchPaused"
                      aria-label="Toggle Execution Queue Dispatch"
                      [disabled]="saving()"
                      (click)="togglePause(!s.general.dispatchPaused)"
                      class="relative inline-flex h-6 w-11 shrink-0 cursor-pointer rounded-full border-2 border-transparent transition-colors duration-200 ease-in-out focus:outline-none disabled:opacity-50"
                      [class]="!s.general.dispatchPaused ? 'bg-emerald-600' : 'bg-zinc-300 dark:bg-zinc-700'">
                <span class="pointer-events-none inline-block h-5 w-5 transform rounded-full bg-white shadow transition duration-200 ease-in-out"
                      [class]="!s.general.dispatchPaused ? 'translate-x-5' : 'translate-x-0'"></span>
              </button>
            </div>

            <div class="border-t border-zinc-200 dark:border-zinc-800 pt-3 flex items-center justify-between gap-4">
              <div>
                <div class="font-medium">Default Worker Task Timeout</div>
                <div class="text-zinc-500">Total execution budget per task (60–7200s, default 1800s / 30 min)</div>
              </div>
              <div class="flex items-center gap-2 shrink-0">
                <input type="number" min="60" max="7200" step="60"
                       [(ngModel)]="timeoutSeconds"
                       class="w-24 px-2 py-1 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-right">
                <span class="text-zinc-500 font-mono w-14">({{ timeoutMinutes() }}m)</span>
                <button type="button" (click)="saveTimeout()" [disabled]="saving()"
                        class="px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 disabled:opacity-50">
                  {{ saved() ? 'Saved' : 'Save' }}
                </button>
              </div>
            </div>

            <div class="border-t border-zinc-200 dark:border-zinc-800 pt-3 flex flex-wrap items-center justify-between gap-4">
              <div>
                <div class="font-medium">Global Concurrency Mode &amp; Limit</div>
                <div class="text-zinc-500">
                  Auto dynamically uses all eligible worker capacity (currently {{ s.general.effectiveConcurrencyLimit ?? s.general.maxConcurrency }} / {{ s.general.eligibleWorkers ?? '?' }} eligible).
                </div>
              </div>
              <div class="flex items-center gap-2 shrink-0">
                <select [(ngModel)]="concurrencyMode"
                        class="px-2 py-1 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900 font-mono">
                  <option value="Auto">Auto (All Eligible)</option>
                  <option value="Manual">Manual Limit</option>
                </select>
                @if (concurrencyMode === 'Manual') {
                  <input type="number" min="1" max="64" step="1"
                         [(ngModel)]="manualConcurrency"
                         class="w-20 px-2 py-1 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-right">
                }
                <button type="button" (click)="saveConcurrency()" [disabled]="saving()"
                        class="px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 disabled:opacity-50">
                  {{ concurrencySaved() ? 'Saved' : 'Apply' }}
                </button>
              </div>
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
        </div>
      }
    </div>
  `
})
export class SettingsGeneralComponent implements OnInit, OnDestroy {
  private readonly api = inject(ApiService);
  private readonly realtime = inject(RealtimeService);
  private sub?: Subscription;

  readonly settings = signal<any>(null);
  readonly saved = signal(false);
  readonly concurrencySaved = signal(false);
  readonly saving = signal(false);
  readonly error = signal('');
  timeoutSeconds = 1800;
  concurrencyMode = 'Auto';
  manualConcurrency = 4;

  ngOnInit() {
    this.load();
    this.sub = this.realtime.events$.subscribe(e => {
      if (e.name === 'settings.updated') this.load();
    });
  }

  ngOnDestroy() {
    this.sub?.unsubscribe();
  }

  async load() {
    const data = await this.api.getSettings();
    this.settings.set(data);
    this.timeoutSeconds = data?.general?.defaultTaskTimeoutSeconds ?? 1800;
    this.concurrencyMode = data?.general?.concurrencyMode || 'Auto';
    this.manualConcurrency = data?.general?.configuredMaxConcurrency ?? Math.max(1, Number(data?.general?.effectiveConcurrencyLimit) || 4);
  }

  timeoutMinutes() {
    return Math.round((Number(this.timeoutSeconds) || 1800) / 60);
  }

  modeBadgeStatus(general: any): string {
    if (general?.autoSyncApprovedRequirements && general?.autoMarkReadyForAi) {
      return general?.dispatchPaused ? 'Paused' : 'Ready';
    }
    if (general?.autoSyncApprovedRequirements || general?.autoMarkReadyForAi) {
      return 'Running';
    }
    return 'Unknown';
  }

  async toggleAutoSync(enabled: boolean) {
    this.saving.set(true);
    this.error.set('');
    try {
      await this.api.updateGeneralSettings(undefined, undefined, enabled, undefined);
      await this.load();
    } catch (e: any) {
      this.error.set(e?.error?.error || e?.message || 'Failed updating Auto Sync policy.');
    } finally {
      this.saving.set(false);
    }
  }

  async toggleAutoReady(enabled: boolean) {
    this.saving.set(true);
    this.error.set('');
    try {
      await this.api.updateGeneralSettings(undefined, undefined, undefined, enabled);
      await this.load();
    } catch (e: any) {
      this.error.set(e?.error?.error || e?.message || 'Failed updating Auto Mark Ready for AI policy.');
    } finally {
      this.saving.set(false);
    }
  }

  async toggleAutoApproveDeployments(enabled: boolean) {
    this.saving.set(true);
    this.error.set('');
    try {
      await this.api.updateGeneralSettings(undefined, undefined, undefined, undefined, undefined, undefined, enabled);
      await this.load();
    } catch (e: any) {
      this.error.set(e?.error?.error || e?.message || 'Failed updating Auto Approve Deployments policy.');
    } finally {
      this.saving.set(false);
    }
  }

  async togglePause(paused: boolean) {
    this.saving.set(true);
    this.error.set('');
    try {
      await this.api.updateGeneralSettings(paused, undefined);
      await this.load();
    } catch (e: any) {
      this.error.set(e?.error?.error || e?.message || 'Failed updating Execution Queue Dispatch.');
    } finally {
      this.saving.set(false);
    }
  }

  async saveTimeout() {
    const clamped = Math.max(60, Math.min(7200, Math.round(Number(this.timeoutSeconds) || 1800)));
    this.timeoutSeconds = clamped;
    this.saving.set(true);
    this.error.set('');
    try {
      await this.api.updateGeneralSettings(undefined, clamped);
      this.saved.set(true);
      setTimeout(() => this.saved.set(false), 2000);
      await this.load();
    } catch (e: any) {
      this.error.set(e?.error?.error || e?.message || 'Failed updating task timeout.');
    } finally {
      this.saving.set(false);
    }
  }

  async saveConcurrency() {
    this.saving.set(true);
    this.error.set('');
    try {
      const limit = this.concurrencyMode === 'Manual'
        ? Math.max(1, Math.min(64, Math.round(Number(this.manualConcurrency) || 4)))
        : undefined;
      await this.api.updateGeneralSettings(undefined, undefined, undefined, undefined, this.concurrencyMode, limit);
      this.concurrencySaved.set(true);
      setTimeout(() => this.concurrencySaved.set(false), 2000);
      await this.load();
    } catch (e: any) {
      this.error.set(e?.error?.error || e?.message || 'Failed updating concurrency settings.');
    } finally {
      this.saving.set(false);
    }
  }
}
