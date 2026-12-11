import { Component, OnInit, inject, signal } from '@angular/core';
import { ApiService } from '../../core/api.service';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-settings-integrations',
  standalone: true,
  imports: [StatusBadgeComponent],
  template: `
    <div class="space-y-4">
      <div>
        <h1 class="text-lg font-semibold">Integrations</h1>
        <p class="text-xs text-zinc-500">Server-side integration status. Secrets are stored server-side via environment variables and encrypted vaults, never returned to clients.</p>
      </div>

      @if (settings(); as s) {
        <div class="grid grid-cols-1 md:grid-cols-2 gap-4 text-xs">
          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-2.5">
            <div class="font-semibold uppercase tracking-wider text-zinc-500 text-[11px]">Jira REST Integration</div>
            <div class="flex justify-between"><span class="text-zinc-500">Base URL</span><span class="font-mono">{{ s.integrations.jiraBaseUrl || 'Unconfigured' }}</span></div>
            <div class="flex justify-between"><span class="text-zinc-500">Service Email</span><span class="font-mono">{{ s.integrations.jiraEmail || 'Unconfigured' }}</span></div>
            <div class="flex justify-between"><span class="text-zinc-500">API Token</span><fc-status-badge [status]="s.integrations.jiraTokenConfigured ? 'Ok' : 'Warning'" [label]="s.integrations.jiraTokenConfigured ? 'Present (Redacted)' : 'Missing'"></fc-status-badge></div>
          </div>

          <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-2.5">
            <div class="font-semibold uppercase tracking-wider text-zinc-500 text-[11px]">n8n Compatibility & Webhooks</div>
            <div class="flex justify-between"><span class="text-zinc-500">X-Runner-Api-Key</span><fc-status-badge [status]="s.integrations.runnerApiKeyConfigured ? 'Ok' : 'Warning'" [label]="s.integrations.runnerApiKeyConfigured ? 'Configured (Redacted)' : 'Unset'"></fc-status-badge></div>
            <div class="text-[11px] text-zinc-500 pt-1">Backward-compatible routes: <code>/api/v1/tasks/intake</code>, <code>/api/v1/jobs/*</code>, <code>/api/v1/deliveries/*</code>, <code>/api/v1/reviews/*</code>, <code>/api/v1/conflicts/*</code>.</div>
          </div>
        </div>
      }
    </div>
  `
})
export class SettingsIntegrationsComponent implements OnInit {
  private readonly api = inject(ApiService);
  readonly settings = signal<any>(null);

  ngOnInit() { this.api.getSettings().then(s => this.settings.set(s)); }
}
