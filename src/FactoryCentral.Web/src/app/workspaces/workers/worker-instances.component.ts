import { Component, HostListener, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { Subscription } from 'rxjs';
import { ApiService } from '../../core/api.service';
import { RealtimeService } from '../../core/realtime.service';
import { ManagedWorkerDto, TemplateWrapperDto } from '../../core/models';
import { DetailDrawerComponent } from '../../shared/detail-drawer.component';
import { StatusBadgeComponent } from '../../shared/status-badge.component';
import { WorkerQuotaCellComponent } from '../../shared/worker-quota-cell.component';

@Component({
  selector: 'fc-worker-instances',
  standalone: true,
  imports: [FormsModule, RouterLink, DetailDrawerComponent, StatusBadgeComponent, WorkerQuotaCellComponent],
  template: `
    <div class="space-y-4">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 class="text-lg font-semibold">Worker Instances</h1>
          <p class="text-xs text-zinc-500">Isolated Docker workers with persistent auth volumes, AI accounts, toolchains, usage & quota, files, and live PTY terminal inside each instance detail.</p>
        </div>
        <button type="button" (click)="openCreate()"
                class="px-3 py-1.5 text-xs font-medium rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">
          + Provision Worker
        </button>
      </div>

      <div class="grid grid-cols-2 lg:grid-cols-4 gap-3 text-xs">
        <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
          <div class="text-[11px] uppercase text-zinc-500">Total Workers</div>
          <div class="text-2xl font-mono font-semibold mt-1">{{ workers().length }}</div>
          <div class="text-[11px] text-zinc-500 mt-0.5">{{ runningCount() }} running containers</div>
        </div>
        <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
          <div class="text-[11px] uppercase text-zinc-500">Busy (Working)</div>
          <div class="text-2xl font-mono font-semibold mt-1 text-sky-600">{{ busyCount() }}</div>
          <div class="text-[11px] text-zinc-500 mt-0.5">Active execution or claim</div>
        </div>
        <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
          <div class="text-[11px] uppercase text-zinc-500">Free (Ready & Idle)</div>
          <div class="text-2xl font-mono font-semibold mt-1 text-emerald-600">{{ freeCount() }}</div>
          <div class="text-[11px] text-zinc-500 mt-0.5">Authenticated & idle in pool</div>
        </div>
        <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
          <div class="text-[11px] uppercase text-zinc-500">Paused / Offline</div>
          <div class="text-2xl font-mono font-semibold mt-1 text-amber-600">{{ unavailableCount() }}</div>
          <div class="text-[11px] text-zinc-500 mt-0.5">Stopped, paused, or unready</div>
        </div>
      </div>

      <div class="flex items-center gap-3">
        <input [ngModel]="search()" (ngModelChange)="search.set($event)" placeholder="Search workers by name or provider..."
               class="w-72 px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900" />
        <select [ngModel]="stateFilter()" (ngModelChange)="stateFilter.set($event)" class="px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">
          <option value="">All States</option>
          <option value="Running">Running</option>
          <option value="Stopped">Stopped</option>
          <option value="Error">Error</option>
        </select>
      </div>

      @if (feedback()) {
        <div class="px-3 py-2 rounded text-xs border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">{{ feedback() }}</div>
      }

      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-visible bg-white dark:bg-zinc-900/60">
        <table class="w-full text-left border-collapse text-xs">
          <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
            <tr>
              <th class="px-4 py-2.5 font-medium">Name / Template</th>
              <th class="px-4 py-2.5 font-medium">Docker Status</th>
              <th class="px-4 py-2.5 font-medium">AI Auth</th>
              <th class="px-4 py-2.5 font-medium">AI Quota</th>
              <th class="px-4 py-2.5 font-medium">Pool</th>
              <th class="px-4 py-2.5 font-medium">Workload</th>
              <th class="px-4 py-2.5 font-medium">SSH Endpoint</th>
              <th class="px-4 py-2.5 font-medium text-right">Controls</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
            @for (w of filtered(); track w.id) {
              <tr class="hover:bg-zinc-50 dark:hover:bg-zinc-900/80 cursor-pointer" (click)="openDetail(w)">
                <td class="px-4 py-2.5">
                  <div class="font-medium text-zinc-900 dark:text-zinc-100">{{ w.displayName }}</div>
                  <div class="text-[11px] font-mono text-zinc-500">{{ w.provider }} · {{ w.templateName || 'custom' }} ({{ w.cpuLimit }}c / {{ w.memoryMiB }}m)</div>
                </td>
                <td class="px-4 py-2.5"><fc-status-badge [status]="w.runtimeState"></fc-status-badge></td>
                <td class="px-4 py-2.5">
                  <fc-status-badge [status]="w.authState"></fc-status-badge>
                  @if (w.safeAccountLabel) {
                    <div class="text-[10px] font-mono text-zinc-400 mt-0.5 truncate max-w-[140px]">{{ w.safeAccountLabel }}</div>
                  }
                </td>
                <td class="px-4 py-2.5" (click)="$event.stopPropagation()">
                  <fc-worker-quota-cell [observation]="w.aiObservation"></fc-worker-quota-cell>
                </td>
                <td class="px-4 py-3" (click)="$event.stopPropagation()">
                  @if (w.inPool) {
                    <div class="space-y-1">
                      <div class="flex flex-wrap items-center gap-1">
                        <fc-status-badge [status]="w.schedulingState || (w.isPaused ? 'Paused' : (w.isDraining ? 'Draining' : (w.schedulingEnabled ? 'Enabled' : 'Disabled')))"
                                         [label]="'Sched: ' + (w.schedulingState || (w.schedulingEnabled ? 'Enabled' : 'Disabled'))"></fc-status-badge>
                        <fc-status-badge [status]="w.dispatchReady ? 'Dispatch Ready' : (w.eligibilityState || 'Warning')"
                                         [label]="w.dispatchReady ? 'Dispatch Ready' : (w.eligibilityState || 'Not Ready')"></fc-status-badge>
                      </div>
                      @if (!w.dispatchReady && w.eligibilityReason) {
                        <div class="text-[11px] text-rose-600 dark:text-rose-400 max-w-xs break-words">{{ w.eligibilityReason }}</div>
                      }
                    </div>
                  } @else {
                    <button type="button" (click)="registerPool(w)" class="text-xs underline text-zinc-600 dark:text-zinc-400">Register</button>
                  }
                </td>
                <td class="px-4 py-2.5 font-mono text-[11px]">
                  @if (w.activeExecution) {
                    <fc-status-badge [status]="w.activeExecution.status" [label]="'Busy · ' + w.activeExecution.issueKey + ' (' + w.activeExecution.status + ')'"></fc-status-badge>
                  } @else if (w.activeClaim) {
                    <fc-status-badge status="Coding" [label]="'Busy · ' + w.activeClaim.ownerKind"></fc-status-badge>
                  } @else if (isFreeWorker(w)) {
                    <fc-status-badge status="Ready" label="Free (Idle)"></fc-status-badge>
                  } @else {
                    <span class="text-zinc-400">Unavailable</span>
                  }
                </td>
                <td class="px-4 py-2.5 font-mono text-[11px] text-zinc-500">
                  {{ w.sshEnabled ? ((w.networkAlias || w.displayName) + ':' + w.sshInternalPort) : 'Disabled' }}
                </td>
                <td class="px-4 py-2.5 text-right whitespace-nowrap" (click)="$event.stopPropagation()">
                  <div class="inline-flex items-center gap-1 relative">
                    @if (w.runtimeState !== 'Running') {
                      <button type="button" (click)="start(w)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Start</button>
                    } @else {
                      <button type="button" (click)="stop(w)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Stop</button>
                    }
                    <button type="button" (click)="restart(w)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Restart</button>
                    <button type="button" (click)="toggleMenu(w.id, $event)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">More ▾</button>

                    @if (openMenuId() === w.id) {
                      <div class="absolute right-0 top-full mt-1 w-36 rounded-md border border-zinc-200 dark:border-zinc-700 bg-white dark:bg-zinc-900 shadow-lg py-1 z-30 text-left">
                        <a [routerLink]="['/workers/instances', w.id]" [queryParams]="{ tab: 'terminal' }" (click)="openMenuId.set(null)"
                           class="block w-full px-3 py-1.5 text-xs hover:bg-zinc-100 dark:hover:bg-zinc-800 text-zinc-800 dark:text-zinc-200">
                          Terminal
                        </a>
                        <button type="button" (click)="openRename(w); openMenuId.set(null)"
                                class="block w-full text-left px-3 py-1.5 text-xs hover:bg-zinc-100 dark:hover:bg-zinc-800 text-zinc-800 dark:text-zinc-200">
                          Rename
                        </button>
                        <div class="my-1 border-t border-zinc-200 dark:border-zinc-800"></div>
                        <button type="button" (click)="remove(w); openMenuId.set(null)"
                                class="block w-full text-left px-3 py-1.5 text-xs hover:bg-rose-50 dark:hover:bg-rose-950/50 text-rose-600 dark:text-rose-400">
                          Delete
                        </button>
                      </div>
                    }
                  </div>
                </td>
              </tr>
            } @empty {
              <tr><td colspan="8" class="px-4 py-6 text-center text-zinc-500">{{ loading() ? 'Loading workers...' : 'No managed workers found.' }}</td></tr>
            }
          </tbody>
        </table>
      </div>

      <!-- Create Worker Drawer -->
      <fc-detail-drawer [open]="createOpen()" title="Provision Managed Worker" subtitle="From Template" (close)="createOpen.set(false)">
        <form (ngSubmit)="createWorker()" class="space-y-3 text-xs">
          <div>
            <label class="block font-medium mb-1">Display Name</label>
            <input name="dn" [(ngModel)]="newForm.displayName" required placeholder="worker-04"
                   class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
          </div>
          <div>
            <label class="block font-medium mb-1">Worker Template</label>
            <select name="tpl" [(ngModel)]="newForm.templateId"
                    class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900">
              @for (t of templates(); track t.template.id) {
                @if (!t.isArchived) {
                  <option [value]="t.template.id">{{ t.template.name }} ({{ t.template.provider }}, v{{ t.template.version }})</option>
                }
              }
            </select>
          </div>
          <div class="pt-2 flex justify-end gap-2">
            <button type="button" (click)="createOpen.set(false)" class="px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700">Cancel</button>
            <button type="submit" class="px-3 py-1.5 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">Provision</button>
          </div>
        </form>
      </fc-detail-drawer>

      <!-- Rename Worker Drawer -->
      <fc-detail-drawer [open]="renameOpen()" title="Rename Worker" subtitle="Update Display Name" (close)="renameOpen.set(false)">
        <form (ngSubmit)="saveRename()" class="space-y-3 text-sm">
          <div>
            <label class="block text-xs font-medium mb-1">Display Name</label>
            <input name="rn" [(ngModel)]="renameForm.displayName" required maxlength="80"
                   class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
          </div>
          <div class="pt-2 flex justify-end gap-2">
            <button type="button" (click)="renameOpen.set(false)" class="px-3.5 py-2 text-xs rounded border border-zinc-300 dark:border-zinc-700">Cancel</button>
            <button type="submit" class="px-3.5 py-2 text-xs font-medium rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">Save Name</button>
          </div>
        </form>
      </fc-detail-drawer>
    </div>
  `
})
export class WorkerInstancesComponent implements OnInit, OnDestroy {
  private readonly api = inject(ApiService);
  private readonly realtime = inject(RealtimeService);
  private readonly router = inject(Router);
  private sub?: Subscription;

  readonly workers = signal<ManagedWorkerDto[]>([]);
  readonly templates = signal<TemplateWrapperDto[]>([]);
  readonly createOpen = signal(false);
  readonly renameOpen = signal(false);
  readonly openMenuId = signal<string | null>(null);
  readonly feedback = signal('');
  readonly search = signal('');
  readonly stateFilter = signal('');
  readonly loading = signal(true);
  newForm = { displayName: '', templateId: '' };
  renameForm = { id: '', displayName: '' };

  readonly filtered = computed(() => {
    const q = this.search().toLowerCase();
    const state = this.stateFilter();
    return this.workers().filter(w =>
      (!q || w.displayName.toLowerCase().includes(q) || w.provider.toLowerCase().includes(q)) &&
      (!state || w.runtimeState === state)
    );
  });

  readonly runningCount = computed(() => this.workers().filter(w => w.runtimeState === 'Running').length);
  readonly busyCount = computed(() => this.workers().filter(w => !!w.activeExecution || !!w.activeClaim).length);
  readonly freeCount = computed(() => this.workers().filter(w => this.isFreeWorker(w)).length);
  readonly unavailableCount = computed(() => Math.max(0, this.workers().length - this.busyCount() - this.freeCount()));

  isFreeWorker(w: ManagedWorkerDto): boolean {
    return !!w.dispatchReady &&
      w.inPool &&
      w.schedulingEnabled &&
      !w.isPaused &&
      !w.isDraining &&
      w.runtimeState === 'Running' &&
      w.authState === 'Authenticated' &&
      !w.activeExecution &&
      !w.activeClaim;
  }

  ngOnInit() {
    this.load();
    this.sub = this.realtime.events$.subscribe(e => {
      if (e.name.startsWith('workers') || e.name.startsWith('executions') || e.name.startsWith('queue')) this.load();
    });
  }

  ngOnDestroy() {
    this.sub?.unsubscribe();
  }

  async load() {
    this.loading.set(true);
    try {
      const [w, t] = await Promise.all([this.api.listWorkers(), this.api.listTemplates(false)]);
      this.workers.set(w);
      this.templates.set(t);
      if (!this.newForm.templateId && t.length > 0) this.newForm.templateId = t[0].template.id;
    } catch (err: any) {
      this.feedback.set(err?.error?.error || err?.message || 'Failed to load workers.');
    } finally {
      this.loading.set(false);
    }
  }

  @HostListener('document:click')
  closeMenu() {
    if (this.openMenuId()) this.openMenuId.set(null);
  }

  toggleMenu(id: string, event: Event) {
    event.stopPropagation();
    this.openMenuId.set(this.openMenuId() === id ? null : id);
  }

  openDetail(w: ManagedWorkerDto) {
    this.router.navigate(['/workers/instances', w.id]);
  }

  openCreate() {
    this.newForm.displayName = '';
    this.createOpen.set(true);
  }

  openRename(w: ManagedWorkerDto) {
    this.renameForm = { id: w.id, displayName: w.displayName };
    this.renameOpen.set(true);
  }

  async saveRename() {
    const name = this.renameForm.displayName.trim();
    if (!name) return;
    try {
      await this.api.patchWorker(this.renameForm.id, { displayName: name });
      this.renameOpen.set(false);
      this.feedback.set(`Renamed worker to '${name}'.`);
      await this.load();
    } catch (err: any) {
      this.feedback.set(err?.error?.error || 'Failed to rename worker.');
    }
  }

  async createWorker() {
    await this.api.createWorker({ displayName: this.newForm.displayName, templateId: this.newForm.templateId || null });
    this.createOpen.set(false);
    this.feedback.set(`Provisioning requested for '${this.newForm.displayName}'.`);
    await this.load();
  }

  async start(w: ManagedWorkerDto) { await this.api.startWorker(w.id); this.feedback.set(`Starting ${w.displayName}...`); await this.load(); }
  async stop(w: ManagedWorkerDto) { await this.api.stopWorker(w.id); this.feedback.set(`Stopping ${w.displayName}...`); await this.load(); }
  async restart(w: ManagedWorkerDto) { await this.api.restartWorker(w.id); this.feedback.set(`Restarting ${w.displayName}...`); await this.load(); }

  async remove(w: ManagedWorkerDto) {
    if (!confirm(`Delete worker '${w.displayName}'? Persistent volumes are preserved by default.`)) return;
    await this.api.deleteWorker(w.id, false);
    this.feedback.set(`Deleted ${w.displayName}.`);
    await this.load();
  }

  async registerPool(w: ManagedWorkerDto) {
    await this.api.registerManagedToPool(w.id);
    this.feedback.set(`Registered '${w.displayName}' in Worker Pool.`);
    await this.load();
  }
}
