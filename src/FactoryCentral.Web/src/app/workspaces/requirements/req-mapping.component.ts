import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ApiService } from '../../core/api.service';
import { JiraMappingDto } from '../../core/models';
import { DetailDrawerComponent } from '../../shared/detail-drawer.component';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

@Component({
  selector: 'fc-req-mapping',
  standalone: true,
  imports: [FormsModule, DetailDrawerComponent, StatusBadgeComponent],
  template: `
    <div class="space-y-4">
      <div class="flex items-center justify-between">
        <div>
          <h1 class="text-lg font-semibold">Jira Project Mapping</h1>
          <p class="text-xs text-zinc-500">Map repository project IDs to Jira project keys, issue types, non-executable review status, and dependency link types.</p>
        </div>
        <button type="button" (click)="openNew()" class="px-3 py-1.5 text-xs font-medium rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">+ Add Mapping</button>
      </div>

      @if (msg()) {
        <div class="px-3 py-2 rounded text-xs border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">{{ msg() }}</div>
      }

      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
        <table class="w-full text-left border-collapse text-xs">
          <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
            <tr>
              <th class="px-4 py-2.5 font-medium">Project ID → Jira</th>
              <th class="px-4 py-2.5 font-medium">Issue Types</th>
              <th class="px-4 py-2.5 font-medium">Review Gate</th>
              <th class="px-4 py-2.5 font-medium">Link Type</th>
              <th class="px-4 py-2.5 font-medium">Validation</th>
              <th class="px-4 py-2.5 font-medium text-right">Actions</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
            @for (m of mappings(); track m.id) {
              <tr>
                <td class="px-4 py-2.5 font-mono font-medium">{{ m.projectId }} → {{ m.jiraProjectKey }}</td>
                <td class="px-4 py-2.5 font-mono text-[11px]">{{ m.epicIssueType }} / {{ m.taskIssueType }}</td>
                <td class="px-4 py-2.5 text-[11px]">Initial: <code>{{ m.initialStatus }}</code> · Ready Label: <code>{{ m.readyForAiLabel }}</code></td>
                <td class="px-4 py-2.5 font-mono text-[11px]">{{ m.dependencyLinkType }}</td>
                <td class="px-4 py-2.5">
                  <fc-status-badge [status]="m.validatedAtUtc ? 'Valid' : 'Pending'" [label]="m.validationDetail || 'Not validated'"></fc-status-badge>
                </td>
                <td class="px-4 py-2.5 text-right space-x-1.5 whitespace-nowrap">
                  <button type="button" (click)="validate(m.id)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">Validate Jira</button>
                  <button type="button" (click)="edit(m)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">Edit</button>
                </td>
              </tr>
            } @empty {
              <tr><td colspan="6" class="px-4 py-6 text-center text-zinc-500">No Jira mappings configured yet.</td></tr>
            }
          </tbody>
        </table>
      </div>

      <fc-detail-drawer [open]="drawerOpen()" [title]="editingId ? 'Edit Jira Mapping' : 'New Jira Mapping'" subtitle="Jira Provisioning Policy" (close)="drawerOpen.set(false)">
        <form (ngSubmit)="save()" class="space-y-3 text-xs">
          <div class="grid grid-cols-2 gap-3">
            <div>
              <label class="block font-medium mb-1">Requirement Project ID</label>
              <input name="pid" [(ngModel)]="form.projectId" required placeholder="entertainment" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
            </div>
            <div>
              <label class="block font-medium mb-1">Jira Project Key</label>
              <input name="jk" [(ngModel)]="form.jiraProjectKey" required placeholder="HWT" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono uppercase" />
            </div>
          </div>
          <div class="grid grid-cols-3 gap-2">
            <div>
              <label class="block font-medium mb-1">Epic Type</label>
              <input name="et" [(ngModel)]="form.epicIssueType" class="w-full px-2.5 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
            </div>
            <div>
              <label class="block font-medium mb-1">Task Type</label>
              <input name="tt" [(ngModel)]="form.taskIssueType" class="w-full px-2.5 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
            </div>
            <div>
              <label class="block font-medium mb-1">Dependency Link</label>
              <input name="dl" [(ngModel)]="form.dependencyLinkType" class="w-full px-2.5 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
            </div>
          </div>
          <div class="grid grid-cols-2 gap-3">
            <div>
              <label class="block font-medium mb-1">Initial Non-Executable Status</label>
              <input name="is" [(ngModel)]="form.initialStatus" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
            </div>
            <div>
              <label class="block font-medium mb-1">Excluded Ready-For-AI Label</label>
              <input name="rl" [(ngModel)]="form.readyForAiLabel" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
            </div>
          </div>
          <label class="flex items-center gap-2"><input type="checkbox" name="cpe" [(ngModel)]="form.createParentEpic" /> Create Parent Epic per Requirement</label>
          <div class="pt-3 flex justify-end gap-2">
            <button type="button" (click)="drawerOpen.set(false)" class="px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700">Cancel</button>
            <button type="submit" class="px-3 py-1.5 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">Save Mapping</button>
          </div>
        </form>
      </fc-detail-drawer>
    </div>
  `
})
export class ReqMappingComponent implements OnInit {
  private readonly api = inject(ApiService);
  readonly mappings = signal<JiraMappingDto[]>([]);
  readonly drawerOpen = signal(false);
  readonly msg = signal('');
  editingId: string | null = null;
  form: any = { projectId: '', jiraProjectKey: '', epicIssueType: 'Epic', taskIssueType: 'Task', dependencyLinkType: 'Blocks', initialStatus: 'To Do', readyForAiLabel: 'ready-for-ai', createParentEpic: true, isActive: true };

  ngOnInit() { this.load(); }
  async load() { this.mappings.set(await this.api.listJiraMappings()); }

  openNew() {
    this.editingId = null;
    this.form = { projectId: '', jiraProjectKey: '', epicIssueType: 'Epic', taskIssueType: 'Task', dependencyLinkType: 'Blocks', initialStatus: 'To Do', readyForAiLabel: 'ready-for-ai', createParentEpic: true, isActive: true };
    this.drawerOpen.set(true);
  }

  edit(m: JiraMappingDto) {
    this.editingId = m.id;
    this.form = { ...m };
    this.drawerOpen.set(true);
  }

  async save() {
    await this.api.saveJiraMapping(this.editingId, this.form);
    this.drawerOpen.set(false);
    this.msg.set('Saved Jira mapping.');
    await this.load();
  }

  async validate(id: string) {
    const res = await this.api.validateJiraMapping(id);
    this.msg.set(res.detail);
    await this.load();
  }
}
