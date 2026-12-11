import { Component, OnInit, inject, signal } from '@angular/core';
import { DatePipe, DecimalPipe } from '@angular/common';
import { ApiService } from '../../core/api.service';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-usage-quota',
  standalone: true,
  imports: [DatePipe, DecimalPipe, StatusBadgeComponent],
  template: `
    <div class="space-y-5">
      <div class="flex items-center justify-between">
        <div>
          <h1 class="text-lg font-semibold">Usage & Quota</h1>
          <p class="text-xs text-zinc-500">Live rate-limit status and usage ledger with explicit telemetry provenance.</p>
        </div>
        <button type="button" (click)="load()" class="px-3 py-1.5 text-xs rounded border border-zinc-200 dark:border-zinc-800">Refresh</button>
      </div>

      @if (data(); as q) {
        <div class="px-3.5 py-2.5 rounded border border-zinc-200 dark:border-zinc-800 bg-zinc-50 dark:bg-zinc-900 text-xs text-zinc-600 dark:text-zinc-300">
          {{ q.note }}
        </div>

        <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
          <div class="px-4 py-2.5 border-b border-zinc-200 dark:border-zinc-800 text-xs font-semibold">Account Quota Telemetry</div>
          <table class="w-full text-left border-collapse text-xs">
            <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
              <tr>
                <th class="px-4 py-2">Account</th>
                <th class="px-4 py-2">Telemetry Source</th>
                <th class="px-4 py-2">Remaining Quota</th>
                <th class="px-4 py-2">24h Measured Usage</th>
                <th class="px-4 py-2">Rate Limit / Reset</th>
              </tr>
            </thead>
            <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
              @for (a of q.accounts; track a.id) {
                <tr>
                  <td class="px-4 py-2.5 font-medium">{{ a.displayName }} <span class="font-mono text-zinc-400">({{ a.provider }})</span></td>
                  <td class="px-4 py-2.5 font-mono text-[11px]">{{ a.latestQuota?.dataSource || 'Unknown' }}</td>
                  <td class="px-4 py-2.5 font-mono text-[11px]">
                    @if (a.latestQuota?.primaryRemainingPercent !== null && a.latestQuota?.primaryRemainingPercent !== undefined) {
                      {{ a.latestQuota.primaryRemainingPercent | number:'1.0-1' }}% remaining
                    } @else {
                      <span class="text-zinc-400">Unsupported / Unknown</span>
                    }
                  </td>
                  <td class="px-4 py-2.5 font-mono text-[11px]">
                    {{ a.usage24h.requestCount }} req · {{ a.usage24h.inputTokens + a.usage24h.outputTokens | number }} tok
                  </td>
                  <td class="px-4 py-2.5">
                    <fc-status-badge [status]="a.latestQuota?.rateLimitStatus || 'Unknown'"></fc-status-badge>
                    @if (a.cooldownUntilUtc) {
                      <span class="ml-2 text-[11px] font-mono text-zinc-500">until {{ a.cooldownUntilUtc | date:'shortTime' }}</span>
                    }
                  </td>
                </tr>
              } @empty {
                <tr><td colspan="5" class="px-4 py-6 text-center text-zinc-500">No AI accounts configured.</td></tr>
              }
            </tbody>
          </table>
        </div>
      }
    </div>
  `
})
export class UsageQuotaComponent implements OnInit {
  private readonly api = inject(ApiService);
  readonly data = signal<any>(null);

  ngOnInit() { this.load(); }
  async load() { this.data.set(await this.api.getQuotaOverview()); }
}
