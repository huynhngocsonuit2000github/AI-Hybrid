import { Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { Subscription } from 'rxjs';
import { ApiService } from '../../core/api.service';
import { RealtimeService } from '../../core/realtime.service';
import { ManagedWorkerDto, TemplateWrapperDto } from '../../core/models';
import { DetailDrawerComponent } from '../../shared/detail-drawer.component';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-worker-instances',
  standalone: true,
  imports: [FormsModule, RouterLink, DetailDrawerComponent, StatusBadgeComponent],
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

      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
        <table class="w-full text-left border-collapse text-xs">
          <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
            <tr>
              <th class="px-4 py-2.5 font-medium">Name / Template</th>
              <th class="px-4 py-2.5 font-medium">Docker Status</th>
              <th class="px-4 py-2.5 font-medium">AI Auth</th>
              <th class="px-4 py-2.5 font-medium">Pool</th>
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
                  @if (w.inPool) {
                    <fc-status-badge [status]="w.isPaused ? 'Paused' : 'Ready'" [label]="w.isPaused ? 'Paused' : 'Registered'"></fc-status-badge>
                  } @else {
                    <button type="button" (click)="registerPool(w)" class="text-[11px] underline text-zinc-600 dark:text-zinc-400">Register</button>
                  }
                </td>
                <td class="px-4 py-2.5 font-mono text-[11px] text-zinc-500">
                  {{ w.sshEnabled ? ((w.networkAlias || w.displayName) + ':' + w.sshInternalPort) : 'Disabled' }}
                </td>
                <td class="px-4 py-2.5 text-right space-x-1 whitespace-nowrap" (click)="$event.stopPropagation()">
                  <a [routerLink]="['/workers/instances', w.id]" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 inline-block">Open Detail →</a>
                  <a [routerLink]="['/workers/instances', w.id]" [queryParams]="{ tab: 'terminal' }" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 inline-block">Terminal</a>
                  @if (w.runtimeState !== 'Running') {
                    <button type="button" (click)="start(w)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">Start</button>
                  } @else {
                    <button type="button" (click)="stop(w)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">Stop</button>
                  }
                  <button type="button" (click)="restart(w)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">Restart</button>
                  <button type="button" (click)="remove(w)" class="px-2 py-1 rounded border border-rose-200 dark:border-rose-900 text-rose-600 dark:text-rose-400">Delete</button>
                </td>
              </tr>
            } @empty {
              <tr><td colspan="6" class="px-4 py-6 text-center text-zinc-500">{{ loading() ? 'Loading workers...' : 'No managed workers found.' }}</td></tr>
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
  readonly feedback = signal('');
  readonly search = signal('');
  readonly stateFilter = signal('');
  readonly loading = signal(true);
  newForm = { displayName: '', templateId: '' };

  readonly filtered = computed(() => {
    const q = this.search().toLowerCase();
    const state = this.stateFilter();
    return this.workers().filter(w =>
      (!q || w.displayName.toLowerCase().includes(q) || w.provider.toLowerCase().includes(q)) &&
      (!state || w.runtimeState === state)
    );
  });

  ngOnInit() {
    this.load();
    this.sub = this.realtime.events$.subscribe(e => {
      if (e.name.startsWith('workers')) this.load();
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

  openDetail(w: ManagedWorkerDto) {
    this.router.navigate(['/workers/instances', w.id]);
  }

  openCreate() {
    this.newForm.displayName = '';
    this.createOpen.set(true);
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
