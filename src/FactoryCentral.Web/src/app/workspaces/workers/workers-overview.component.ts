import { Component, OnInit, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { ApiService } from '../../core/api.service';
import { ManagedWorkerDto } from '../../core/models';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-workers-overview',
  standalone: true,
  imports: [RouterLink, StatusBadgeComponent],
  template: `
    <div class="space-y-5">
      <div class="flex items-center justify-between">
        <div>
          <h1 class="text-lg font-semibold">Workers Overview</h1>
          <p class="text-xs text-zinc-500">Docker lifecycle status is tracked independently from execution pool eligibility.</p>
        </div>
        <a routerLink="/workers/instances" class="px-3 py-1.5 text-xs rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">Manage Instances</a>
      </div>

      <div class="grid grid-cols-2 md:grid-cols-4 gap-3">
        <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
          <div class="text-[11px] uppercase text-zinc-500">Total Containers</div>
          <div class="text-2xl font-mono font-semibold mt-1">{{ workers().length }}</div>
        </div>
        <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
          <div class="text-[11px] uppercase text-zinc-500">Running</div>
          <div class="text-2xl font-mono font-semibold mt-1 text-emerald-600">{{ countState('Running') }}</div>
        </div>
        <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
          <div class="text-[11px] uppercase text-zinc-500">AI Authenticated</div>
          <div class="text-2xl font-mono font-semibold mt-1">{{ countAuth('Authenticated') }}</div>
        </div>
        <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60">
          <div class="text-[11px] uppercase text-zinc-500">Pool Registered</div>
          <div class="text-2xl font-mono font-semibold mt-1">{{ inPoolCount() }}</div>
        </div>
      </div>

      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
        <table class="w-full text-left border-collapse text-xs">
          <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
            <tr>
              <th class="px-4 py-2.5 font-medium">Worker</th>
              <th class="px-4 py-2.5 font-medium">Provider</th>
              <th class="px-4 py-2.5 font-medium">Docker Lifecycle</th>
              <th class="px-4 py-2.5 font-medium">AI Auth</th>
              <th class="px-4 py-2.5 font-medium">Pool Eligibility</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
            @for (w of workers(); track w.id) {
              <tr class="hover:bg-zinc-50 dark:hover:bg-zinc-900/80 cursor-pointer" [routerLink]="['/workers/instances', w.id]">
                <td class="px-4 py-2.5 font-medium underline-offset-2 hover:underline">{{ w.displayName }}</td>
                <td class="px-4 py-2.5 font-mono">{{ w.provider }}</td>
                <td class="px-4 py-2.5"><fc-status-badge [status]="w.runtimeState"></fc-status-badge></td>
                <td class="px-4 py-2.5"><fc-status-badge [status]="w.authState"></fc-status-badge></td>
                <td class="px-4 py-2.5">
                  @if (!w.inPool) {
                    <span class="text-zinc-400">Not in pool</span>
                  } @else if (w.isPaused) {
                    <fc-status-badge status="Paused"></fc-status-badge>
                  } @else if (w.isDraining) {
                    <fc-status-badge status="Draining"></fc-status-badge>
                  } @else {
                    <fc-status-badge status="Ready" label="Eligible"></fc-status-badge>
                  }
                </td>
              </tr>
            } @empty {
              <tr><td colspan="5" class="px-4 py-6 text-center text-zinc-500">No managed workers created yet.</td></tr>
            }
          </tbody>
        </table>
      </div>
    </div>
  `
})
export class WorkersOverviewComponent implements OnInit {
  private readonly api = inject(ApiService);
  readonly workers = signal<ManagedWorkerDto[]>([]);

  ngOnInit() {
    this.api.listWorkers().then(w => this.workers.set(w)).catch(() => {});
  }

  countState = (s: string) => this.workers().filter(w => w.runtimeState === s).length;
  countAuth = (s: string) => this.workers().filter(w => w.authState === s).length;
  inPoolCount = () => this.workers().filter(w => w.inPool).length;
}
