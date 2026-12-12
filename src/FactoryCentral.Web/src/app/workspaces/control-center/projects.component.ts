import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { ApiService } from '../../core/api.service';
import { JiraMappingDto, ProjectConfigView, TaskExecutionDto } from '../../core/models';
import { DetailDrawerComponent } from '../../shared/detail-drawer.component';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-projects',
  standalone: true,
  imports: [FormsModule, DetailDrawerComponent, StatusBadgeComponent],
  template: `
    <div class="space-y-6">
      <div class="flex flex-wrap items-center justify-between gap-4">
        <div>
          <h1 class="text-xl font-semibold">Projects</h1>
          <p class="text-sm text-zinc-500">Manage repository execution configurations and Requirement-to-Jira project mappings in one place.</p>
        </div>
        <div class="flex items-center gap-2">
          <button type="button" (click)="openNew()" class="px-3.5 py-2 text-xs font-medium rounded-md bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">
            + Add Project
          </button>
        </div>
      </div>

      @if (msg()) {
        <div class="px-4 py-2.5 rounded-lg text-sm border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900 flex items-center justify-between">
          <span>{{ msg() }}</span>
          <button type="button" (click)="msg.set('')" class="text-xs text-zinc-400 hover:text-zinc-700">✕</button>
        </div>
      }

      <!-- Execution Projects Table -->
      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
        <table class="w-full text-left border-collapse text-sm">
          <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-xs">
            <tr>
              <th class="px-4 py-3 font-medium">Project / Jira Key</th>
              <th class="px-4 py-3 font-medium">GitHub Repository</th>
              <th class="px-4 py-3 font-medium">Activity (Queue / Active / PRs)</th>
              <th class="px-4 py-3 font-medium">Concurrency & Workers</th>
              <th class="px-4 py-3 font-medium">Status</th>
              <th class="px-4 py-3 font-medium text-right">Actions</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
            @for (row of projects(); track row.project.id) {
              <tr class="hover:bg-zinc-50 dark:hover:bg-zinc-900/80 cursor-pointer" (click)="openProject(row.project.id)">
                <td class="px-4 py-3">
                  <div class="font-medium text-zinc-900 dark:text-zinc-100">{{ row.project.name }}</div>
                  <div class="text-xs font-mono text-zinc-500 mt-0.5">Jira: {{ row.project.projectKey }} · {{ row.project.preferredProvider || 'any provider' }}</div>
                </td>
                <td class="px-4 py-3 font-mono text-xs">
                  <div>{{ row.project.url }}</div>
                  <div class="text-zinc-400">branch: {{ row.project.defaultBranch }} · {{ row.project.workspaceStrategy }}</div>
                </td>
                <td class="px-4 py-3 font-mono text-xs">
                  <span>{{ projectStat(row, 'queued') }}q</span>
                  <span class="mx-1 text-zinc-400">·</span>
                  <span class="text-sky-600">{{ projectStat(row, 'active') }}a</span>
                  <span class="mx-1 text-zinc-400">·</span>
                  <span class="text-emerald-600">{{ projectStat(row, 'pr') }} PRs</span>
                  <span class="ml-1 text-zinc-400">({{ projectStat(row, 'total') }} total)</span>
                </td>
                <td class="px-4 py-3 font-mono text-xs">
                  max {{ row.project.maxConcurrency }} · {{ row.assignedWorkers.length === 0 ? 'shared pool' : row.assignedWorkers.length + ' pinned' }}
                </td>
                <td class="px-4 py-3">
                  <fc-status-badge [status]="row.project.isExecutionEnabled ? 'Ready' : 'Paused'" [label]="row.project.isExecutionEnabled ? 'Enabled' : 'Disabled'"></fc-status-badge>
                </td>
                <td class="px-4 py-3 text-right space-x-1.5 whitespace-nowrap" (click)="$event.stopPropagation()">
                  <button type="button" (click)="edit(row.project)" class="px-2.5 py-1 text-xs rounded border border-zinc-200 dark:border-zinc-700">Edit</button>
                  <button type="button" (click)="removeProject(row.project)" class="px-2.5 py-1 text-xs rounded border border-rose-200 dark:border-rose-900 text-rose-600 dark:text-rose-400">Delete</button>
                </td>
              </tr>
            } @empty {
              <tr><td colspan="6" class="px-4 py-8 text-center text-zinc-500">No projects configured yet.</td></tr>
            }
          </tbody>
        </table>
      </div>

      <!-- Execution Project Drawer -->
      <fc-detail-drawer [open]="drawerOpen()" [title]="editingId ? 'Edit Project Config' : 'New Project Config'" subtitle="Execution Target" (close)="drawerOpen.set(false)">
        <form (ngSubmit)="save()" class="space-y-3 text-sm">
          <div class="grid grid-cols-2 gap-3">
            <div>
              <label class="block text-xs font-medium mb-1">Project Name</label>
              <input name="n" [(ngModel)]="form.name" required class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
            </div>
            <div>
              <label class="block text-xs font-medium mb-1">Jira Project Key</label>
              <input name="pk" [(ngModel)]="form.projectKey" required placeholder="ENT" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono uppercase" />
            </div>
          </div>
          <div>
            <label class="block text-xs font-medium mb-1">GitHub URL</label>
            <input name="url" [(ngModel)]="form.url" required placeholder="https://github.com/org/repo" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
          </div>
          <div class="grid grid-cols-3 gap-3">
            <div>
              <label class="block text-xs font-medium mb-1">Default Branch</label>
              <input name="br" [(ngModel)]="form.defaultBranch" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono text-xs" />
            </div>
            <div>
              <label class="block text-xs font-medium mb-1">Provider</label>
              <select name="pp" [(ngModel)]="form.preferredProvider" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900 text-xs">
                <option value="">Any</option>
                <option value="codex">codex</option>
                <option value="agy">agy</option>
              </select>
            </div>
            <div>
              <label class="block text-xs font-medium mb-1">Max Concurrency</label>
              <input name="mc" type="number" min="1" max="16" [(ngModel)]="form.maxConcurrency" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
            </div>
          </div>
          <div class="grid grid-cols-2 gap-3">
            <div>
              <label class="block text-xs font-medium mb-1">GitHub Credential</label>
              <select name="cred" [(ngModel)]="form.credentialId" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900 text-xs">
                <option [ngValue]="null">None (public read)</option>
                @for (c of credentials(); track c.id) {
                  <option [value]="c.id">{{ c.name }} ({{ c.username }})</option>
                }
              </select>
            </div>
            <div>
              <label class="block text-xs font-medium mb-1">Access Mode</label>
              <select name="am" [(ngModel)]="form.accessMode" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900 text-xs">
                <option value="public">public</option>
                <option value="authenticated_read">authenticated_read</option>
                <option value="authenticated_read_write">authenticated_read_write</option>
              </select>
            </div>
          </div>
          <label class="flex items-center gap-2 pt-1 text-xs">
            <input type="checkbox" name="en" [(ngModel)]="form.isExecutionEnabled" /> Execution Enabled
          </label>
          <div class="pt-3 flex justify-end gap-2">
            <button type="button" (click)="drawerOpen.set(false)" class="px-3.5 py-2 text-xs rounded border border-zinc-300 dark:border-zinc-700">Cancel</button>
            <button type="submit" class="px-3.5 py-2 text-xs font-medium rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">Save Project</button>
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
  readonly mappings = signal<JiraMappingDto[]>([]);
  readonly executions = signal<TaskExecutionDto[]>([]);
  readonly credentials = signal<any[]>([]);
  readonly drawerOpen = signal(false);
  readonly mappingDrawerOpen = signal(false);
  readonly msg = signal('');
  editingId: string | null = null;
  editingMappingId: string | null = null;
  form: any = { name: '', projectKey: '', url: '', defaultBranch: 'main', preferredProvider: '', maxConcurrency: 2, credentialId: null, accessMode: 'public', isExecutionEnabled: true };
  mappingForm: any = { projectId: '', jiraProjectKey: '', epicIssueType: 'Epic', taskIssueType: 'Task', dependencyLinkType: 'Blocks', initialStatus: 'To Do', readyForAiLabel: 'ready-for-ai', correlationFieldId: '', createParentEpic: false, isActive: true };

  ngOnInit() { this.load(); }

  async load() {
    const [p, m, c, q] = await Promise.all([
      this.api.listProjects(),
      this.api.listJiraMappings(),
      this.api.listCredentials(),
      this.api.getQueue()
    ]);
    this.projects.set(p);
    this.mappings.set(m);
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
    try {
      const saved = this.editingId
        ? await this.api.updateProject(this.editingId, this.form)
        : await this.api.createProject(this.form);
      const projectId = saved?.id || saved?.project?.id || this.editingId;
      const slug = (this.form.name || '').trim().toLowerCase();
      const jiraKey = (this.form.projectKey || '').trim().toUpperCase();
      const parts = ['Project saved'];

      if (slug && jiraKey) {
        try {
          const existing = this.mappings().find(m =>
            m.projectId.toLowerCase() === slug || m.jiraProjectKey.toUpperCase() === jiraKey
          );
          const payload = existing
            ? { ...existing, projectId: slug, jiraProjectKey: jiraKey, isActive: true }
            : { projectId: slug, jiraProjectKey: jiraKey, epicIssueType: 'Epic', taskIssueType: 'Task', dependencyLinkType: 'Blocks', initialStatus: 'To Do', readyForAiLabel: 'ready-for-ai', correlationFieldId: '', createParentEpic: false, isActive: true };
          const savedMap = await this.api.saveJiraMapping(existing?.id || null, payload);
          const jRes = await this.api.validateJiraMapping(savedMap.id);
          parts.push(`Jira: ${jRes?.detail || jiraKey}`);
        } catch (err: any) {
          parts.push(`Jira mapping saved (${jiraKey}), verify skipped: ${err?.error?.error || err?.message || 'not configured'}`);
        }
      }

      if (projectId) {
        try {
          const gRes = await this.api.verifyProject(projectId);
          parts.push(`GitHub: ${gRes?.detail || 'verified'}`);
        } catch (err: any) {
          parts.push(`GitHub verify failed: ${err?.error?.error || err?.message || 'error'}`);
        }
      }

      this.drawerOpen.set(false);
      this.msg.set(parts.join(' · '));
      await this.load();
    } catch (err: any) {
      this.msg.set(err?.error?.error || err?.message || 'Failed to save project.');
    }
  }

  async verify(id: string) {
    const res = await this.api.verifyProject(id);
    this.msg.set(res.detail);
    await this.load();
  }

  openNewMapping() {
    this.editingMappingId = null;
    this.mappingForm = { projectId: '', jiraProjectKey: '', epicIssueType: 'Epic', taskIssueType: 'Task', dependencyLinkType: 'Blocks', initialStatus: 'To Do', readyForAiLabel: 'ready-for-ai', correlationFieldId: '', createParentEpic: false, isActive: true };
    this.mappingDrawerOpen.set(true);
  }

  editMapping(m: JiraMappingDto) {
    this.editingMappingId = m.id;
    this.mappingForm = { ...m };
    this.mappingDrawerOpen.set(true);
  }

  async saveMapping() {
    await this.api.saveJiraMapping(this.editingMappingId, this.mappingForm);
    this.mappingDrawerOpen.set(false);
    this.msg.set('Saved Jira project mapping.');
    await this.load();
  }

  async validateMapping(id: string) {
    const res = await this.api.validateJiraMapping(id);
    this.msg.set(res.detail);
    await this.load();
  }

  async deleteMapping(id: string) {
    await this.api.deleteJiraMapping(id);
    this.msg.set('Deleted Jira project mapping.');
    await this.load();
  }

  async removeProject(p: any) {
    if (!confirm(`Delete project '${p.name}' (${p.projectKey || 'no key'}) and all related Jira mappings, executions, queue items, and requirement sync records?`)) return;
    try {
      await this.api.deleteProject(p.id);
      this.msg.set(`Deleted project '${p.name}' and related records.`);
      await this.load();
    } catch (err: any) {
      this.msg.set(err?.error?.error || err?.message || 'Failed to delete project.');
    }
  }
}
