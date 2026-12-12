import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ApiService } from '../../core/api.service';
import { DetailDrawerComponent } from '../../shared/detail-drawer.component';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-settings-integrations',
  standalone: true,
  imports: [FormsModule, DetailDrawerComponent, StatusBadgeComponent],
  template: `
    <div class="space-y-6">
      <div>
        <h1 class="text-xl font-semibold">Integrations & Credentials</h1>
        <p class="text-sm text-zinc-500">Configure Jira Cloud credentials, encrypted GitHub PATs, n8n Runner key status, and the Trusted GitHub Publication Policy.</p>
      </div>

      @if (msg()) {
        <div class="px-4 py-2.5 rounded-lg text-sm border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900 flex items-center justify-between">
          <span>{{ msg() }}</span>
          <button type="button" (click)="msg.set('')" class="text-xs text-zinc-400 hover:text-zinc-700">✕</button>
        </div>
      }

      <!-- Top Cards: Jira Connection Config & n8n -->
      <div class="grid grid-cols-1 lg:grid-cols-3 gap-4">
        <form (ngSubmit)="saveJira()" class="lg:col-span-2 p-5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-4 text-sm">
          <div class="flex items-center justify-between">
            <div>
              <h2 class="text-xs font-semibold uppercase tracking-wider text-zinc-500">Jira REST Connection</h2>
              <p class="text-xs text-zinc-500 mt-0.5">API tokens are encrypted with AES-GCM server-side and never returned to clients.</p>
            </div>
            <fc-status-badge
              [status]="jiraTestOk() === true ? 'Connected' : (jiraForm.tokenConfigured ? 'Ok' : 'Warning')"
              [label]="jiraStatusLabel()">
            </fc-status-badge>
          </div>

          <div class="grid grid-cols-1 md:grid-cols-2 gap-3">
            <div>
              <label class="block text-xs font-medium text-zinc-600 dark:text-zinc-400 mb-1">Jira Base URL</label>
              <input name="jurl" [(ngModel)]="jiraForm.baseUrl" required placeholder="https://your-site.atlassian.net"
                     class="w-full px-3 py-2 rounded-md border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
            </div>
            <div>
              <label class="block text-xs font-medium text-zinc-600 dark:text-zinc-400 mb-1">Service Email</label>
              <input name="jmail" [(ngModel)]="jiraForm.email" required placeholder="bot@company.com"
                     class="w-full px-3 py-2 rounded-md border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
            </div>
            <div>
              <label class="block text-xs font-medium text-zinc-600 dark:text-zinc-400 mb-1">Atlassian Cloud ID (Optional OAuth/Ex proxy)</label>
              <input name="jcid" [(ngModel)]="jiraForm.cloudId" placeholder="Leave blank for direct site URL"
                     class="w-full px-3 py-2 rounded-md border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
            </div>
            <div>
              <label class="block text-xs font-medium text-zinc-600 dark:text-zinc-400 mb-1">Jira API Token {{ jiraForm.tokenConfigured ? '(leave blank to keep stored)' : '' }}</label>
              <input name="jtok" type="password" [(ngModel)]="jiraForm.apiToken" [placeholder]="jiraForm.tokenConfigured ? '•••••••• (stored)' : 'Paste Jira API token'"
                     class="w-full px-3 py-2 rounded-md border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
            </div>
          </div>

          <div class="flex flex-wrap items-center justify-end gap-2 pt-1">
            <button type="button" (click)="testJira()" class="px-3.5 py-2 text-xs rounded-md border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">
              Test Connection
            </button>
            <button type="submit" class="px-3.5 py-2 text-xs font-medium rounded-md bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">
              Encrypt & Save Jira Config
            </button>
          </div>
        </form>

        <div class="p-5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-3 text-sm">
          <div class="text-xs font-semibold uppercase tracking-wider text-zinc-500">n8n Compatibility & Webhooks</div>
          <div class="flex items-center justify-between">
            <span class="text-zinc-600 dark:text-zinc-400">X-Runner-Api-Key</span>
            <fc-status-badge [status]="runnerKeyConfigured() ? 'Ok' : 'Warning'" [label]="runnerKeyConfigured() ? 'Configured (Redacted)' : 'Unset'"></fc-status-badge>
          </div>
          <div class="text-xs text-zinc-500 leading-relaxed pt-1">
            Preserved routes: <code>/api/v1/tasks/intake</code>, <code>/api/v1/jobs/*</code>, <code>/api/v1/deliveries/*</code>, <code>/api/v1/reviews/*</code>, <code>/api/v1/conflicts/*</code>.
          </div>
        </div>
      </div>

      <!-- Trusted GitHub Publication Policy (moved from Requirement Sync) -->
      <form (ngSubmit)="savePolicy()" class="p-5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-4 text-sm">
        <div class="flex items-center justify-between">
          <div>
            <h2 class="text-xs font-semibold uppercase tracking-wider text-zinc-500">Trusted GitHub Publication Policy</h2>
            <p class="text-xs text-zinc-500 mt-0.5">Fail-closed provenance verification pinning repository numeric ID, merged PR actors, branch, and allowed projects.</p>
          </div>
          <fc-status-badge [status]="srcForm.isEnabled ? 'Running' : 'Paused'" [label]="srcForm.isEnabled ? 'Polling Enabled' : 'Sync Paused'"></fc-status-badge>
        </div>

        <div class="grid grid-cols-1 md:grid-cols-4 gap-3">
          <div>
            <label class="block text-xs font-medium text-zinc-600 dark:text-zinc-400 mb-1">Repo Owner</label>
            <input name="ro" [(ngModel)]="srcForm.repoOwner" class="w-full px-3 py-2 rounded-md border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
          </div>
          <div>
            <label class="block text-xs font-medium text-zinc-600 dark:text-zinc-400 mb-1">Repository</label>
            <input name="rn" [(ngModel)]="srcForm.repoName" class="w-full px-3 py-2 rounded-md border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
          </div>
          <div>
            <label class="block text-xs font-medium text-zinc-600 dark:text-zinc-400 mb-1">Expected Repo ID</label>
            <input name="rid" type="number" [(ngModel)]="srcForm.expectedRepositoryId" class="w-full px-3 py-2 rounded-md border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
          </div>
          <div>
            <label class="block text-xs font-medium text-zinc-600 dark:text-zinc-400 mb-1">Branch / Poll (s)</label>
            <div class="flex gap-2">
              <input name="br" [(ngModel)]="srcForm.branch" class="w-1/2 px-3 py-2 rounded-md border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
              <input name="pi" type="number" [(ngModel)]="srcForm.pollingIntervalSeconds" class="w-1/2 px-3 py-2 rounded-md border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
            </div>
          </div>
        </div>

        <div class="grid grid-cols-1 md:grid-cols-4 gap-3">
          <div>
            <label class="block text-xs font-medium text-zinc-600 dark:text-zinc-400 mb-1">Authorized GitHub Actor IDs (CSV)</label>
            <input name="aids" [(ngModel)]="actorIdsCsv" placeholder="120291698" class="w-full px-3 py-2 rounded-md border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
          </div>
          <div>
            <label class="block text-xs font-medium text-zinc-600 dark:text-zinc-400 mb-1">Authorized Logins (CSV)</label>
            <input name="pub" [(ngModel)]="publishersCsv" placeholder="huynhngocsonuit2000github" class="w-full px-3 py-2 rounded-md border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
          </div>
          <div>
            <label class="block text-xs font-medium text-zinc-600 dark:text-zinc-400 mb-1">Allowed Project IDs (CSV, blank=all mapped)</label>
            <input name="apid" [(ngModel)]="allowedProjectsCsv" placeholder="entertainment" class="w-full px-3 py-2 rounded-md border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
          </div>
          <div>
            <label class="block text-xs font-medium text-zinc-600 dark:text-zinc-400 mb-1">GitHub API Token Credential</label>
            <select name="cred" [(ngModel)]="srcForm.credentialId" class="w-full px-3 py-2 rounded-md border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900 text-xs">
              <option [ngValue]="null">Unauthenticated (public read, 60/hr limit)</option>
              @for (c of credentials(); track c.id) {
                <option [value]="c.id">{{ c.name }} ({{ c.username }})</option>
              }
            </select>
          </div>
        </div>

        <div class="flex flex-wrap items-center justify-between gap-3 pt-1">
          <div class="flex flex-wrap items-center gap-5 text-xs">
            <label class="flex items-center gap-2"><input type="checkbox" name="mpr" [(ngModel)]="srcForm.requireMergedPrProvenance" /> Require Merged Single-File PR Provenance</label>
            <label class="flex items-center gap-2"><input type="checkbox" name="sig" [(ngModel)]="srcForm.requireCommitSignature" /> Require Verified Commit Signature</label>
          </div>
          <button type="submit" class="px-3.5 py-2 text-xs font-medium rounded-md bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">
            Save Publication Policy
          </button>
        </div>
      </form>

      <!-- GitHub Credentials Table (consolidated from Settings -> Credentials) -->
      <div class="space-y-3">
        <div class="flex items-center justify-between">
          <div>
            <h2 class="text-sm font-semibold">GitHub Personal Access Tokens</h2>
            <p class="text-xs text-zinc-500">Encrypted GitHub PAT credentials for project repositories and authenticated Knowledge Repository polling.</p>
          </div>
          <button type="button" (click)="drawerOpen.set(true)" class="px-3.5 py-2 text-xs font-medium rounded-md bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">
            + Add GitHub Credential
          </button>
        </div>

        <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
          <table class="w-full text-left border-collapse text-sm">
            <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-xs">
              <tr>
                <th class="px-4 py-3 font-medium">Name</th>
                <th class="px-4 py-3 font-medium">GitHub Username</th>
                <th class="px-4 py-3 font-medium">Status</th>
                <th class="px-4 py-3 font-medium">Detail</th>
                <th class="px-4 py-3 font-medium text-right">Actions</th>
              </tr>
            </thead>
            <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
              @for (c of credentials(); track c.id) {
                <tr>
                  <td class="px-4 py-3 font-medium">{{ c.name }}</td>
                  <td class="px-4 py-3 font-mono text-xs">{{ c.username }}</td>
                  <td class="px-4 py-3"><fc-status-badge [status]="c.authStatus"></fc-status-badge></td>
                  <td class="px-4 py-3 text-xs text-zinc-500">{{ c.detail || '-' }}</td>
                  <td class="px-4 py-3 text-right space-x-1.5 whitespace-nowrap">
                    <button type="button" (click)="testCred(c.id)" class="px-2.5 py-1 text-xs rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Test</button>
                    <button type="button" (click)="removeCred(c.id)" class="px-2.5 py-1 text-xs rounded border border-rose-200 dark:border-rose-900 text-rose-600 dark:text-rose-400">Delete</button>
                  </td>
                </tr>
              } @empty {
                <tr><td colspan="5" class="px-4 py-6 text-center text-zinc-500">No GitHub credentials stored yet.</td></tr>
              }
            </tbody>
          </table>
        </div>
      </div>

      <fc-detail-drawer [open]="drawerOpen()" title="Add GitHub Credential" subtitle="Server-Side Encrypted PAT" (close)="drawerOpen.set(false)">
        <form (ngSubmit)="createCred()" class="space-y-3 text-sm">
          <div>
            <label class="block text-xs font-medium mb-1">Credential Name</label>
            <input name="n" [(ngModel)]="credForm.name" required class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
          </div>
          <div>
            <label class="block text-xs font-medium mb-1">GitHub Username</label>
            <input name="u" [(ngModel)]="credForm.username" required class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
          </div>
          <div>
            <label class="block text-xs font-medium mb-1">Personal Access Token</label>
            <input name="t" type="password" [(ngModel)]="credForm.token" required class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
          </div>
          <div class="pt-3 flex justify-end gap-2">
            <button type="button" (click)="drawerOpen.set(false)" class="px-3.5 py-2 text-xs rounded border border-zinc-300 dark:border-zinc-700">Cancel</button>
            <button type="submit" class="px-3.5 py-2 text-xs rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 font-medium">Encrypt & Save</button>
          </div>
        </form>
      </fc-detail-drawer>
    </div>
  `
})
export class SettingsIntegrationsComponent implements OnInit {
  private readonly api = inject(ApiService);
  readonly credentials = signal<any[]>([]);
  readonly drawerOpen = signal(false);
  readonly msg = signal('');
  readonly runnerKeyConfigured = signal(false);
  readonly jiraTestOk = signal<boolean | null>(null);
  readonly jiraTestDetail = signal('');

  jiraForm = { baseUrl: '', cloudId: '', email: '', apiToken: '', tokenConfigured: false };
  srcForm: any = {};
  publishersCsv = '';
  actorIdsCsv = '';
  allowedProjectsCsv = '';
  credForm = { name: '', username: '', token: '' };

  ngOnInit() { this.load(); }

  jiraStatusLabel(): string {
    if (this.jiraTestDetail()) return this.jiraTestDetail();
    if (this.jiraForm.tokenConfigured) return 'Token Configured';
    return 'Not Configured';
  }

  async load() {
    const [settings, reqOverview, creds] = await Promise.all([
      this.api.getSettings(),
      this.api.getRequirementOverview(false),
      this.api.listCredentials()
    ]);
    this.runnerKeyConfigured.set(Boolean(settings.integrations?.runnerApiKeyConfigured));
    this.jiraForm = {
      baseUrl: settings.integrations?.jiraBaseUrl || '',
      cloudId: settings.integrations?.jiraCloudId || '',
      email: settings.integrations?.jiraEmail || '',
      apiToken: '',
      tokenConfigured: Boolean(settings.integrations?.jiraTokenConfigured)
    };
    this.srcForm = { ...reqOverview.source };
    this.publishersCsv = this.parseArr(reqOverview.source.authorizedPublishersJson).join(', ');
    this.actorIdsCsv = this.parseArr(reqOverview.source.authorizedActorIdsJson).join(', ');
    this.allowedProjectsCsv = this.parseArr(reqOverview.source.allowedProjectIdsJson).join(', ');
    this.credentials.set(creds);
  }

  private parseArr(json?: string): string[] {
    if (!json) return [];
    try { return (JSON.parse(json) as any[]).map(x => String(x)); }
    catch { return []; }
  }

  async saveJira() {
    const res = await this.api.saveJiraSettings({
      baseUrl: this.jiraForm.baseUrl,
      cloudId: this.jiraForm.cloudId,
      email: this.jiraForm.email,
      apiToken: this.jiraForm.apiToken || undefined
    });
    this.jiraForm.apiToken = '';
    this.jiraForm.tokenConfigured = Boolean(res.jiraTokenConfigured);
    this.msg.set('Jira settings encrypted and saved.');
  }

  async testJira() {
    const res = await this.api.testJiraSettings({
      baseUrl: this.jiraForm.baseUrl,
      cloudId: this.jiraForm.cloudId,
      email: this.jiraForm.email,
      apiToken: this.jiraForm.apiToken || undefined
    });
    this.jiraTestOk.set(res.connected);
    this.jiraTestDetail.set(res.connected ? `Connected (${res.displayName})` : (res.error || 'Failed'));
    this.msg.set(res.connected ? `Jira connection verified as ${res.displayName}.` : `Jira test failed: ${res.error}`);
  }

  async savePolicy() {
    const publishers = this.publishersCsv.split(',').map(s => s.trim()).filter(Boolean);
    const actorIds = this.actorIdsCsv.split(',').map(s => Number(s.trim())).filter(n => Number.isSafeInteger(n) && n > 0);
    const allowedProjects = this.allowedProjectsCsv.split(',').map(s => s.trim()).filter(Boolean);
    await this.api.updateRequirementSource({
      repoOwner: this.srcForm.repoOwner,
      repoName: this.srcForm.repoName,
      branch: this.srcForm.branch,
      approvedPathPrefix: this.srcForm.approvedPathPrefix || 'requirements/approved',
      authorizedPublishers: publishers,
      authorizedActorIds: actorIds,
      allowedProjectIds: allowedProjects,
      expectedRepositoryId: this.srcForm.expectedRepositoryId ? Number(this.srcForm.expectedRepositoryId) : null,
      requireMergedPrProvenance: Boolean(this.srcForm.requireMergedPrProvenance),
      requireCommitSignature: Boolean(this.srcForm.requireCommitSignature),
      pollingIntervalSeconds: Number(this.srcForm.pollingIntervalSeconds) || 120,
      isEnabled: Boolean(this.srcForm.isEnabled),
      credentialId: this.srcForm.credentialId || null
    });
    this.msg.set('Trusted GitHub Publication Policy saved.');
    await this.load();
  }

  async createCred() {
    await this.api.createCredential(this.credForm);
    this.credForm = { name: '', username: '', token: '' };
    this.drawerOpen.set(false);
    this.msg.set('GitHub credential encrypted and saved.');
    await this.load();
  }

  async testCred(id: string) {
    const res = await this.api.testCredential(id);
    this.msg.set(res.detail);
    await this.load();
  }

  async removeCred(id: string) {
    await this.api.deleteCredential(id);
    this.msg.set('Deleted credential.');
    await this.load();
  }
}
