import { Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { Subscription } from 'rxjs';
import { ApiService } from '../../core/api.service';
import { RealtimeService } from '../../core/realtime.service';
import { ManagedWorkerDto, PoolWorkerView, ProjectConfigView } from '../../core/models';
import { DetailDrawerComponent } from '../../shared/detail-drawer.component';
import { StatusBadgeComponent } from '../../shared/status-badge.component';
import { WorkerQuotaCellComponent } from '../../shared/worker-quota-cell.component';

@Component({
  selector: 'fc-worker-pool',
  standalone: true,
  imports: [FormsModule, RouterLink, DetailDrawerComponent, StatusBadgeComponent, WorkerQuotaCellComponent],
  template: `
    <div class="space-y-4">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 class="text-xl font-semibold">Worker Pool</h1>
          <p class="text-sm text-zinc-500">Infrastructure scheduling pool. Filter or assign workers by project, adjust priority, pause or drain safely.</p>
        </div>
        <div class="flex flex-wrap items-center gap-2">
          <select [ngModel]="selectedProjectId()" (ngModelChange)="selectProject($event)"
                  class="px-3 py-2 text-xs rounded-md border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">
            <option value="">All Projects</option>
            @for (pr of projects(); track pr.project.id) {
              <option [value]="pr.project.id">{{ pr.project.name }} ({{ pr.project.projectKey }})</option>
            }
          </select>
          @if (selectedProjectId()) {
            <a [routerLink]="['/control-center/projects', selectedProjectId()]" [queryParams]="{ tab: 'pool' }"
               class="px-3 py-2 text-xs rounded-md border border-zinc-200 dark:border-zinc-800 hover:bg-zinc-100 dark:hover:bg-zinc-800">Open Project →</a>
          }
          @if (unregistered().length > 0) {
            <select [(ngModel)]="registerWorkerId" class="px-3 py-2 text-xs rounded-md border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">
              @for (mw of unregistered(); track mw.id) {
                <option [value]="mw.id">{{ mw.displayName }}</option>
              }
            </select>
            <button type="button" (click)="registerSelected()" class="px-3.5 py-2 text-xs font-medium rounded-md bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">
              + Register Managed Worker
            </button>
          }
        </div>
      </div>

      @if (msg()) {
        <div class="px-4 py-2.5 rounded-lg text-sm border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">{{ msg() }}</div>
      }

      <div class="grid grid-cols-2 lg:grid-cols-5 gap-3 text-xs">
        <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
          <div class="text-[11px] uppercase text-zinc-500">Pool Workers</div>
          <div class="text-2xl font-mono font-semibold mt-1">{{ filteredPool().length }}</div>
          <div class="text-[11px] text-zinc-500 mt-0.5">Eligible: {{ busyCount() + freeCount() }} · {{ utilizationPercent() }}% util</div>
        </div>
        <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
          <div class="text-[11px] uppercase text-zinc-500">Busy (Working)</div>
          <div class="text-2xl font-mono font-semibold mt-1 text-sky-600">{{ busyCount() }}</div>
          <div class="text-[11px] text-zinc-500 mt-0.5">Executing tasks right now</div>
        </div>
        <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
          <div class="text-[11px] uppercase text-zinc-500">Idle Eligible</div>
          <div class="text-2xl font-mono font-semibold mt-1 text-emerald-600">{{ freeCount() }}</div>
          <div class="text-[11px] text-zinc-500 mt-0.5">Ready with capacity</div>
        </div>
        <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
          <div class="text-[11px] uppercase text-zinc-500">Unavailable / Paused</div>
          <div class="text-2xl font-mono font-semibold mt-1 text-amber-600">{{ unavailableCount() }}</div>
          <div class="text-[11px] text-zinc-500 mt-0.5">Paused, cooldown, offline or auth</div>
        </div>
        <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
          <div class="text-[11px] uppercase text-zinc-500">Worker Utilization</div>
          <div class="text-2xl font-mono font-semibold mt-1">{{ utilizationPercent() }}%</div>
          <div class="text-[11px] text-zinc-500 mt-0.5">{{ busyCount() }} / {{ busyCount() + freeCount() }} eligible</div>
        </div>
      </div>

      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-x-auto bg-white dark:bg-zinc-900/60">
        <table class="w-full text-left border-collapse text-sm">
          <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-xs">
            <tr>
              <th class="px-3 py-2.5 font-medium">Worker / Priority</th>
              <th class="px-3 py-2.5 font-medium">SSH & AI Auth</th>
              <th class="px-3 py-2.5 font-medium">AI Quota</th>
              <th class="px-3 py-2.5 font-medium">Projects</th>
              <th class="px-3 py-2.5 font-medium">Admin Scheduling</th>
              <th class="px-3 py-2.5 font-medium">Dispatch Eligibility</th>
              <th class="px-3 py-2.5 font-medium">Current Execution</th>
              <th class="px-3 py-2.5 font-medium text-right">Actions</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
            @for (p of filteredPool(); track p.worker.workerId) {
              <tr>
                <td class="px-3 py-2.5">
                  <a [routerLink]="['/workers/instances', p.worker.workerId]" class="font-medium hover:underline">{{ p.worker.displayName }}</a>
                  <div class="text-xs font-mono text-zinc-500 mt-0.5">priority={{ p.worker.priority }} · {{ p.worker.isManagedWorker ? 'managed' : 'external' }}</div>
                </td>
                <td class="px-3 py-2.5 font-mono text-xs space-y-1">
                  <div class="flex items-center gap-1.5">
                    <span>{{ p.worker.host }}:{{ p.worker.port }}</span>
                    <fc-status-badge [status]="p.worker.sshStatus === 'connected' ? 'connected' : 'Warning'"
                                     [label]="'ssh:' + p.worker.sshStatus"></fc-status-badge>
                  </div>
                  @if (p.worker.detail && p.worker.sshStatus !== 'connected') {
                    <div class="text-[11px] text-rose-600 dark:text-rose-400 font-sans max-w-[180px] break-words">{{ p.worker.detail }}</div>
                  }
                  <div class="flex items-center gap-1.5">
                    <span class="text-zinc-400">{{ p.aiSelection?.provider || 'unassigned' }}</span>
                    <fc-status-badge [status]="p.authState || 'Unknown'" [label]="'Auth: ' + (p.authState || 'Unknown')"></fc-status-badge>
                  </div>
                </td>
                <td class="px-3 py-2.5">
                  <fc-worker-quota-cell [observation]="p.aiObservation"></fc-worker-quota-cell>
                </td>
                <td class="px-3 py-2.5 font-mono text-xs max-w-[160px] break-words">
                  {{ projectLabel(p.projectIds) }}
                </td>
                <td class="px-3 py-2.5">
                  <fc-status-badge [status]="p.schedulingState || (p.worker.schedulingEnabled ? (p.worker.isDraining ? 'Draining' : (p.worker.isPaused ? 'Paused' : 'Enabled')) : 'Disabled')"></fc-status-badge>
                  @if (p.worker.isPaused && p.worker.pausedReason) {
                    <div class="mt-1 text-[11px] text-amber-600 dark:text-amber-400 max-w-[180px] break-words">{{ p.worker.pausedReason }}</div>
                  }
                </td>
                <td class="px-3 py-2.5">
                  <fc-status-badge [status]="p.dispatchReady ? 'Dispatch Ready' : (p.eligibilityState || 'Not Ready')"
                                   [label]="p.dispatchReady ? 'Dispatch Ready' : (p.eligibilityState || 'Not Ready')"></fc-status-badge>
                  @if (!p.dispatchReady && p.eligibilityReason) {
                    <div class="mt-1 text-[11px] text-rose-600 dark:text-rose-400 max-w-[180px] break-words">{{ p.eligibilityReason }}</div>
                  }
                </td>
                <td class="px-3 py-2.5 font-mono text-xs">
                  @if (p.activeExecution) {
                    <fc-status-badge [status]="p.activeExecution.status" [label]="'Busy · ' + p.activeExecution.issueKey + ' (' + p.activeExecution.status + ')'"></fc-status-badge>
                  } @else {
                    <fc-status-badge [status]="p.dispatchReady ? 'Ready' : 'Warning'"
                                     [label]="p.idleCategory || (p.dispatchReady ? 'No eligible task' : 'Unavailable')"></fc-status-badge>
                    @if (p.idleReason && p.idleReason !== p.idleCategory) {
                      <div class="mt-1 font-sans text-[11px] text-zinc-500 max-w-[180px] break-words">{{ p.idleReason }}</div>
                    }
                  }
                </td>
                <td class="px-3 py-2.5 text-right space-x-1 whitespace-nowrap">
                  <button type="button" (click)="openEdit(p)" class="px-2.5 py-1 text-xs rounded border border-zinc-200 dark:border-zinc-700">Configure</button>
                  <button type="button" (click)="toggleDrain(p)" class="px-2.5 py-1 text-xs rounded border border-zinc-200 dark:border-zinc-700">{{ p.worker.isDraining ? 'Undrain' : 'Drain' }}</button>
                  <button type="button" (click)="remove(p)" class="px-2.5 py-1 text-xs rounded border border-rose-200 dark:border-rose-900 text-rose-600 dark:text-rose-400">Remove</button>
                </td>
              </tr>
            } @empty {
              <tr><td colspan="8" class="px-4 py-8 text-center text-zinc-500">No workers match this project filter.</td></tr>
            }
          </tbody>
        </table>
      </div>

      <fc-detail-drawer [open]="!!editing()" [title]="editing()?.worker?.displayName || ''" subtitle="Pool Configuration & Project Scope" (close)="editing.set(null)">
        @if (editing(); as item) {
          <form (ngSubmit)="saveConfig()" class="space-y-3 text-sm">
            <div class="grid grid-cols-2 gap-3">
              <div>
                <label class="block text-xs font-medium mb-1">Priority (lower runs first)</label>
                <input name="pri" type="number" [(ngModel)]="cfg.priority" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
              </div>
              <div class="flex items-end pb-2">
                <label class="flex items-center gap-2 text-xs"><input type="checkbox" name="se" [(ngModel)]="cfg.schedulingEnabled" /> Scheduling Enabled</label>
              </div>
            </div>
            <div>
              <label class="block text-xs font-medium mb-1">Supported Models (comma-separated, empty = all)</label>
              <input name="mods" [(ngModel)]="cfg.modelsCsv" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
            </div>
            <div>
              <label class="block text-xs font-medium mb-1">Assigned Projects (none checked = serves all enabled projects)</label>
              <div class="space-y-1 max-h-44 overflow-y-auto p-2.5 rounded border border-zinc-200 dark:border-zinc-800 text-xs">
                @for (pr of projects(); track pr.project.id) {
                  <label class="flex items-center gap-2">
                    <input type="checkbox" [checked]="cfg.projectIds.has(pr.project.id)" (change)="toggleProject(pr.project.id)" />
                    <span>{{ pr.project.name }} ({{ pr.project.projectKey }})</span>
                  </label>
                }
              </div>
            </div>
            <div class="pt-3 flex justify-end gap-2">
              <button type="button" (click)="editing.set(null)" class="px-3.5 py-2 text-xs rounded border border-zinc-300 dark:border-zinc-700">Cancel</button>
              <button type="submit" class="px-3.5 py-2 text-xs font-medium rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">Apply</button>
            </div>
          </form>
        }
      </fc-detail-drawer>
    </div>
  `
})
export class WorkerPoolComponent implements OnInit, OnDestroy {
  private readonly api = inject(ApiService);
  private readonly realtime = inject(RealtimeService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private rtSub?: Subscription;
  readonly pool = signal<PoolWorkerView[]>([]);
  readonly managed = signal<ManagedWorkerDto[]>([]);
  readonly projects = signal<ProjectConfigView[]>([]);
  readonly selectedProjectId = signal('');
  readonly editing = signal<PoolWorkerView | null>(null);
  readonly msg = signal('');
  registerWorkerId = '';
  cfg = { priority: 100, schedulingEnabled: true, modelsCsv: '', projectIds: new Set<string>() };

  readonly filteredPool = computed(() => {
    const pid = this.selectedProjectId();
    if (!pid) return this.pool();
    return this.pool().filter(p => p.projectIds.length === 0 || p.projectIds.includes(pid));
  });

  readonly busyCount = computed(() => this.filteredPool().filter(p => !!p.activeExecution).length);
  readonly freeCount = computed(() => this.filteredPool().filter(p => p.dispatchReady && !p.activeExecution).length);
  readonly unavailableCount = computed(() => Math.max(0, this.filteredPool().length - this.busyCount() - this.freeCount()));
  readonly utilizationPercent = computed(() => {
    const eligible = this.busyCount() + this.freeCount();
    return eligible > 0 ? Math.round((this.busyCount() * 1000) / eligible) / 10 : 0;
  });

  ngOnInit() {
    this.selectedProjectId.set(this.route.snapshot.queryParamMap.get('projectId') || '');
    this.load();
    this.rtSub = this.realtime.events$.subscribe(e => {
      if (e.name.startsWith('workers') || e.name.startsWith('executions') || e.name.startsWith('queue')) {
        this.load();
      }
    });
  }

  ngOnDestroy() {
    this.rtSub?.unsubscribe();
  }

  async load() {
    const [pl, mw, pr] = await Promise.all([this.api.listPool(), this.api.listWorkers(), this.api.listProjects()]);
    this.pool.set(pl);
    this.managed.set(mw);
    this.projects.set(pr);
    const unreg = this.unregistered();
    if (!this.registerWorkerId && unreg.length > 0) this.registerWorkerId = unreg[0].id;
  }

  selectProject(id: string) {
    this.selectedProjectId.set(id);
    this.router.navigate([], { relativeTo: this.route, queryParams: { projectId: id || null }, queryParamsHandling: 'merge', replaceUrl: true });
  }

  projectLabel(ids: string[]): string {
    if (!ids || ids.length === 0) return 'All / Shared';
    const names = ids.map(id => this.projects().find(p => p.project.id === id)?.project.name || id.slice(0, 6));
    return names.join(', ');
  }

  unregistered = () => this.managed().filter(m => !this.pool().some(p => p.worker.workerId === m.id));

  async registerSelected() {
    if (!this.registerWorkerId) return;
    await this.api.registerManagedToPool(this.registerWorkerId);
    this.msg.set('Registered worker to execution pool.');
    await this.load();
  }

  openEdit(p: PoolWorkerView) {
    this.editing.set(p);
    let mods: string[] = [];
    try { mods = JSON.parse(p.worker.supportedModelsJson || '[]'); } catch {}
    this.cfg = {
      priority: p.worker.priority,
      schedulingEnabled: p.worker.schedulingEnabled,
      modelsCsv: mods.join(', '),
      projectIds: new Set(p.projectIds)
    };
  }

  toggleProject(id: string) {
    if (this.cfg.projectIds.has(id)) this.cfg.projectIds.delete(id);
    else this.cfg.projectIds.add(id);
  }

  async saveConfig() {
    const item = this.editing();
    if (!item) return;
    const supportedModels = this.cfg.modelsCsv.split(',').map(s => s.trim()).filter(Boolean);
    await this.api.configurePoolWorker(item.worker.workerId, {
      priority: this.cfg.priority,
      schedulingEnabled: this.cfg.schedulingEnabled,
      supportedModels,
      projectIds: Array.from(this.cfg.projectIds)
    });
    this.editing.set(null);
    this.msg.set('Updated pool configuration.');
    await this.load();
  }

  async toggleDrain(p: PoolWorkerView) {
    await this.api.configurePoolWorker(p.worker.workerId, { isDraining: !p.worker.isDraining });
    await this.load();
  }

  async remove(p: PoolWorkerView) {
    await this.api.removeFromPool(p.worker.workerId);
    this.msg.set(`Removed '${p.worker.displayName}' from pool (container preserved).`);
    await this.load();
  }
}
