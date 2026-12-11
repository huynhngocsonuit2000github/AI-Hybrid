import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ApiService } from '../../core/api.service';
import { ManagedWorkerDto } from '../../core/models';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-environment-tools',
  standalone: true,
  imports: [FormsModule, StatusBadgeComponent],
  template: `
    <div class="space-y-4">
      <div class="flex items-center justify-between gap-4">
        <div>
          <h1 class="text-lg font-semibold">Environment & Tools</h1>
          <p class="text-xs text-zinc-500">Inspect runtime environment variables, masked secret references, toolchain probes, and install catalog packages.</p>
        </div>
        <select [(ngModel)]="selectedWorkerId" (ngModelChange)="loadEnv()" class="w-56 px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">
          @for (w of workers(); track w.id) {
            <option [value]="w.id">{{ w.displayName }} ({{ w.runtimeState }})</option>
          }
        </select>
      </div>

      @if (msg()) {
        <div class="px-3 py-2 rounded text-xs border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">{{ msg() }}</div>
      }

      @if (env(); as e) {
        <div class="grid grid-cols-1 lg:grid-cols-2 gap-4">
          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-2.5 text-xs">
            <div class="font-semibold uppercase tracking-wider text-zinc-500 text-[11px]">Container Context & Volumes</div>
            <div class="flex justify-between"><span class="text-zinc-500">Linux User</span><span class="font-mono">{{ e.linuxUser }}</span></div>
            <div class="flex justify-between"><span class="text-zinc-500">Shell</span><span class="font-mono">{{ e.shell }}</span></div>
            <div class="flex justify-between"><span class="text-zinc-500">Workspace Volume</span><span class="font-mono">{{ e.workspaceVolumeName }}</span></div>
            <div class="flex justify-between"><span class="text-zinc-500">Auth Volume</span><span class="font-mono">{{ e.authVolumeName }}</span></div>
            <div class="flex justify-between"><span class="text-zinc-500">Auth Context Aligned</span><fc-status-badge [status]="e.authContextAligned ? 'Ok' : 'Warning'"></fc-status-badge></div>
          </div>

          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-2 text-xs">
            <div class="font-semibold uppercase tracking-wider text-zinc-500 text-[11px]">Observed Toolchains</div>
            @for (t of e.toolchains; track t.id) {
              <div class="flex items-center justify-between py-1 border-b border-zinc-100 dark:border-zinc-800 last:border-0">
                <span>{{ t.name }}</span>
                <span class="font-mono text-[11px]">{{ t.version || t.status }}</span>
              </div>
            }
          </div>
        </div>
      }

      <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-3">
        <div class="text-xs font-semibold uppercase tracking-wider text-zinc-500">Approved Toolchain Catalog</div>
        <div class="grid grid-cols-1 md:grid-cols-3 gap-2">
          @for (pkg of catalog(); track pkg.id) {
            <div class="p-3 rounded border border-zinc-200 dark:border-zinc-800 flex items-center justify-between gap-2 text-xs">
              <div>
                <div class="font-medium">{{ pkg.name }}</div>
                <div class="text-[11px] text-zinc-500">{{ pkg.category }}</div>
              </div>
              <button type="button" (click)="install(pkg.id)" class="px-2 py-1 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Install</button>
            </div>
          }
        </div>
      </div>
    </div>
  `
})
export class EnvironmentToolsComponent implements OnInit {
  private readonly api = inject(ApiService);
  readonly workers = signal<ManagedWorkerDto[]>([]);
  readonly catalog = signal<any[]>([]);
  readonly env = signal<any>(null);
  readonly msg = signal('');
  selectedWorkerId = '';

  async ngOnInit() {
    const [w, c] = await Promise.all([this.api.listWorkers(), this.api.getPackageCatalog()]);
    this.workers.set(w);
    this.catalog.set(c);
    if (w.length > 0) {
      this.selectedWorkerId = w[0].id;
      await this.loadEnv();
    }
  }

  async loadEnv() {
    if (!this.selectedWorkerId) return;
    this.env.set(await this.api.getWorkerEnvironment(this.selectedWorkerId).catch(() => null));
  }

  async install(pkgId: string) {
    if (!this.selectedWorkerId) return;
    await this.api.installPackages(this.selectedWorkerId, [pkgId]);
    this.msg.set(`Queued installation of '${pkgId}'. Worker will rebuild cleanly.`);
  }
}
