import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { ApiService } from '../../core/api.service';
import { ProjectConfigView, TaskExecutionDto } from '../../core/models';
import { DetailDrawerComponent } from '../../shared/detail-drawer.component';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-projects',
  standalone: true,
  imports: [FormsModule, RouterLink, DetailDrawerComponent, StatusBadgeComponent],
  template: `
    <div class="space-y-4">
      <div class="flex items-center justify-between">
        <div>
          <h1 class="text-lg font-semibold">Projects</h1>
          <p class="text-xs text-zinc-500">Project-centric orchestration. Select a project to manage its queue, assigned worker pool, executions, PRs, and repository config.</p>
        </div>
        <button type="button" (click)="openNew()" class="px-3 py-1.5 text-xs font-medium rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">
          + Add Project
        </button>
      </div>

      @if (msg()) {
        <div class="px-3 py-2 rounded text-xs border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">{{ msg() }}</div>
      }

      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
        <table class="w-full text-left border-collapse text-xs">
          <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
            <tr>
              <th class="px-4 py-2.5 font-medium">Project / Jira Key</th>
              <th class="px-4 py-2.5 font-medium">GitHub Repository</th>
              <th class="px-4 py-2.5 font-medium">Activity (Queue / Active / PRs)</th>
              <th class="px-4 py-2.5 font-medium">Concurrency & Workers</th>
              <th class="px-4 py-2.5 font-medium">Status</th>
              <th class="px-4 py-2.5 font-medium text-right">Actions</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
            @for (row of projects(); track row.project.id) {
              <tr class="hover:bg-zinc-50 dark:hover:bg-zinc-900/80 cursor-pointer" (click)="openProject(row.project.id)">
                <td class="px-4 py-2.5">
                  <div class="font-medium text-zinc-900 dark:text-zinc-100">{{ row.project.name }}</div>
                  <div class="text-[11px] font-mono text-zinc-500">Jira: {{ row.project.projectKey }} · {{ row.project.preferredProvider || 'any provider' }}</div>
                </td>
                <td class="px-4 py-2.5 font-mono text-[11px]">
                  <div>{{ row.project.url }}</div>
                  <div class="text-zinc-400">branch: {{ row.project.defaultBranch }} · {{ row.project.workspaceStrategy }}</div>
                </td>
                <td class="px-4 py-2.5 font-mono text-[11px]">
                  <span>{{ projectStat(row, 'queued') }}q</span>
                  <span class="mx-1 text-zinc-400">·</span>
                  <span class="text-sky-600">{{ projectStat(row, 'active') }}a</span>
                  <span class="mx-1 text-zinc-400">·</span>
                  <span class="text-emerald-600">{{ projectStat(row, 'pr') }} PRs</span>
                  <span class="ml-1 text-zinc-400">({{ projectStat(row, 'total') }} total)</span>
                </td>
                <td class="px-4 py-2.5 font-mono text-[11px]">
                  max {{ row.project.maxConcurrency }} · {{ row.assignedWorkers.length === 0 ? 'shared pool' : row.assignedWorkers.length + ' pinned' }}
                </td>
                <td class="px-4 py-2.5">
                  <fc-status-badge [status]="row.project.isExecutionEnabled ? 'Ready' : 'Paused'" [label]="row.project.isExecutionEnabled ? 'Enabled' : 'Disabled'"></fc-status-badge>
                </td>
                <td class="px-4 py-2.5 text-right space-x-1.5 whitespace-nowrap" (click)="$event.stopPropagation()">
                  <a [routerLink]="['/control-center/projects', row.project.id]" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800 inline-block">Open Project →</a>
                  <button type="button" (click)="verify(row.project.id)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">Verify GitHub</button>
                  <button type="button" (click)="edit(row.project)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">Edit</button>
                </td>
              </tr>
            } @empty {
              <tr><td colspan="6" class="px-4 py-6 text-center text-zinc-500">No projects configured yet.</td></tr>
            }
          </tbody>
        </table>
      </div>

      <fc-detail-drawer [open]="drawerOpen()" [title]="editingId ? 'Edit Project Config' : 'New Project Config'" subtitle="Execution Target" (close)="drawerOpen.set(false)">
        <form (ngSubmit)="save()" class="space-y-3 text-xs">
          <div class="grid grid-cols-2 gap-3">
            <div>
              <label class="block font-medium mb-1">Project Name</label>
              <input name="n" [(ngModel)]="form.name" required class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
            </div>
            <div>
              <label class="block font-medium mb-1">Jira Project Key</label>
              <input name="pk" [(ngModel)]="form.projectKey" required placeholder="HWT" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono uppercase" />
            </div>
          </div>
          <div>
            <label class="block font-medium mb-1">GitHub URL</label>
            <input name="url" [(ngModel)]="form.url" required placeholder="https://github.com/org/repo" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
          </div>
          <div class="grid grid-cols-3 gap-3">
            <div>
              <label class="block font-medium mb-1">Default Branch</label>
              <input name="br" [(ngModel)]="form.defaultBranch" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
            </div>
            <div>
              <label class="block font-medium mb-1">Provider</label>
              <select name="pp" [(ngModel)]="form.preferredProvider" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900">
                <option value="">Any</option>
                <option value="codex">codex</option>
                <option value="agy">agy</option>
              </select>
            </div>
            <div>
              <label class="block font-medium mb-1">Max Concurrency</label>
              <input name="mc" type="number" min="1" max="16" [(ngModel)]="form.maxConcurrency" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
            </div>
          </div>
          <div class="grid grid-cols-2 gap-3">
            <div>
              <label class="block font-medium mb-1">GitHub Credential</label>
              <select name="cred" [(ngModel)]="form.credentialId" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900">
                <option [ngValue]="null">None (public read)</option>
                @for (c of credentials(); track c.id) {
                  <option [value]="c.id">{{ c.name }} ({{ c.username }})</option>
                }
              </select>
            </div>
            <div>
              <label class="block font-medium mb-1">Access Mode</label>
              <select name="am" [(ngModel)]="form.accessMode" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900">
                <option value="public">public</option>
                <option value="authenticated_read">authenticated_read</option>
                <option value="authenticated_read_write">authenticated_read_write</option>
              </select>
            </div>
          </div>
          <label class="flex items-center gap-2 pt-1">
            <input type="checkbox" name="en" [(ngModel)]="form.isExecutionEnabled" /> Execution Enabled
          </label>
          <div class="pt-3 flex justify-end gap-2">
            <button type="button" (click)="drawerOpen.set(false)" class="px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700">Cancel</button>
            <button type="submit" class="px-3 py-1.5 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">Save Project</button>
          </div>
        </form>
      </fc-detail-drawer>
    </div>
  `
})
export class ProjectsComponent implements OnInit {
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);
  readonly projects = signal<ProjectConfigView[]>([]);
  readonly executions = signal<TaskExecutionDto[]>([]);
  readonly credentials = signal<any[]>([]);
  readonly drawerOpen = signal(false);
  readonly msg = signal('');
  editingId: string | null = null;
  form: any = { name: '', projectKey: '', url: '', defaultBranch: 'main', preferredProvider: '', maxConcurrency: 2, credentialId: null, accessMode: 'public', isExecutionEnabled: true };

  ngOnInit() { this.load(); }

  async load() {
    const [p, c, q] = await Promise.all([this.api.listProjects(), this.api.listCredentials(), this.api.getQueue()]);
    this.projects.set(p);
    this.credentials.set(c);
    this.executions.set(q?.items || []);
  }

  openProject(id: string) {
    this.router.navigate(['/control-center/projects', id]);
  }

  projectStat(row: ProjectConfigView, metric: 'queued' | 'active' | 'pr' | 'total'): number {
    const prefix = row.project.projectKey ? `${row.project.projectKey.toUpperCase()}-` : '';
    const mine = this.executions().filter(e =>
      e.repositoryId === row.project.id ||
      (e.repositoryName && e.repositoryName === row.project.name) ||
      (prefix && e.issueKey?.toUpperCase().startsWith(prefix))
    );
    if (metric === 'queued') return mine.filter(e => e.status === 'Queued' || e.status === 'Recovery Required').length;
    if (metric === 'active') return mine.filter(e => ['Preparing', 'Coding', 'Verifying', 'Delivering'].includes(e.status)).length;
    if (metric === 'pr') return mine.filter(e => e.status === 'PR Created' || !!e.prUrl).length;
    return mine.length;
  }

  openNew() {
    this.editingId = null;
    this.form = { name: '', projectKey: '', url: '', defaultBranch: 'main', preferredProvider: '', maxConcurrency: 2, credentialId: null, accessMode: 'public', isExecutionEnabled: true };
    this.drawerOpen.set(true);
  }

  edit(p: any) {
    this.editingId = p.id;
    this.form = { ...p };
    this.drawerOpen.set(true);
  }

  async save() {
    if (this.editingId) await this.api.updateProject(this.editingId, this.form);
    else await this.api.createProject(this.form);
    this.drawerOpen.set(false);
    this.msg.set('Project saved.');
    await this.load();
  }

  async verify(id: string) {
    const res = await this.api.verifyProject(id);
    this.msg.set(res.detail);
    await this.load();
  }
}
