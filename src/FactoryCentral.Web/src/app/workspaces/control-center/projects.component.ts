import { Component, OnInit, computed, inject, signal } from '@angular/core';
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
          <button type="button" (click)="openWizard()" class="px-3.5 py-2 text-xs font-medium rounded-md bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900">
            + Onboard Project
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
      <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-x-auto bg-white dark:bg-zinc-900/60">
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
                <td class="px-4 py-3 font-mono text-xs min-w-0">
                  <div class="break-all">{{ row.project.url }}</div>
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
                  {{ row.project.maxConcurrency <= 0 ? 'Auto' : 'max ' + row.project.maxConcurrency }} · {{ row.assignedWorkers.length === 0 ? 'shared pool' : row.assignedWorkers.length + ' pinned' }}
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

      <!-- Only surface Knowledge Metadata/Atlas Sync-Back if any entry failed or needs retry -->
      @for (errItem of failedSyncOutboxes(); track errItem.id) {
        <div class="px-4 py-2.5 rounded-lg border border-amber-300 dark:border-amber-900 bg-amber-50 dark:bg-amber-950/30 flex flex-wrap items-center justify-between gap-2 text-xs">
          <div class="font-mono text-amber-900 dark:text-amber-200">
            <strong>{{ errItem.projectId }}</strong> · {{ errItem.targetPath }} ({{ errItem.state }})
            @if (errItem.lastError) { <span class="text-rose-600 dark:text-rose-400">· {{ errItem.lastError }}</span> }
          </div>
          <button type="button" (click)="syncMetadataNow(errItem.projectId)" class="px-2.5 py-1 rounded border border-amber-400 text-amber-900 dark:text-amber-100 hover:bg-amber-100 dark:hover:bg-amber-900/50">
            Retry Sync
          </button>
        </div>
      }

      <!-- 4-Step Project Onboarding Wizard Drawer -->
      <fc-detail-drawer [open]="wizardOpen()" title="Project Onboarding Wizard" [subtitle]="'Step ' + wizardStep() + ' of 4'" (close)="wizardOpen.set(false)">
        <div class="space-y-4 text-xs">
          <!-- Step Indicator -->
          <div class="grid grid-cols-4 gap-1.5 font-mono text-[11px]">
            <div class="p-2 rounded border text-center" [class]="wizardStep() === 1 ? 'border-zinc-900 dark:border-zinc-100 font-semibold bg-zinc-100 dark:bg-zinc-800' : 'border-zinc-200 dark:border-zinc-800 text-zinc-500'">1. Knowledge</div>
            <div class="p-2 rounded border text-center" [class]="wizardStep() === 2 ? 'border-zinc-900 dark:border-zinc-100 font-semibold bg-zinc-100 dark:bg-zinc-800' : 'border-zinc-200 dark:border-zinc-800 text-zinc-500'">2. GitHub</div>
            <div class="p-2 rounded border text-center" [class]="wizardStep() === 3 ? 'border-zinc-900 dark:border-zinc-100 font-semibold bg-zinc-100 dark:bg-zinc-800' : 'border-zinc-200 dark:border-zinc-800 text-zinc-500'">3. Jira</div>
            <div class="p-2 rounded border text-center" [class]="wizardStep() === 4 ? 'border-zinc-900 dark:border-zinc-100 font-semibold bg-zinc-100 dark:bg-zinc-800' : 'border-zinc-200 dark:border-zinc-800 text-zinc-500'">4. Review</div>
          </div>

          @if (wizardError()) {
            <div class="p-2.5 rounded border border-rose-200 dark:border-rose-900 bg-rose-50 dark:bg-rose-950/40 text-rose-700 dark:text-rose-300">
              {{ wizardError() }}
            </div>
          }
          @if (wizardInfo()) {
            <div class="p-2.5 rounded border border-emerald-200 dark:border-emerald-900 bg-emerald-50 dark:bg-emerald-950/40 text-emerald-700 dark:text-emerald-300">
              {{ wizardInfo() }}
            </div>
          }

          <!-- STEP 1: KNOWLEDGE PROJECT -->
          @if (wizardStep() === 1) {
            <div class="space-y-3">
              <div class="flex items-center justify-between">
                <div class="text-zinc-500">
                  Knowledge Source: <span class="font-mono text-zinc-800 dark:text-zinc-200">{{ discovery()?.source?.repoOwner }}/{{ discovery()?.source?.repoName }}&#64;{{ discovery()?.source?.branch }}</span>
                </div>
                <button type="button" (click)="loadDiscovery(true)" [disabled]="wizardBusy()" class="px-2.5 py-1 rounded border border-zinc-300 dark:border-zinc-700">
                  {{ wizardBusy() ? 'Scanning...' : 'Refresh Discovery' }}
                </button>
              </div>

              <div class="space-y-2 max-h-64 overflow-y-auto pr-1">
                @for (dp of discovery()?.projects || []; track dp.projectId) {
                  <button type="button"
                          [disabled]="dp.alreadyOnboardedLocally"
                          (click)="selectDiscoveredProject(dp)"
                          class="w-full text-left p-3 rounded-md border transition disabled:opacity-50 disabled:cursor-not-allowed"
                          [class]="wiz.projectId === dp.projectId ? 'border-zinc-900 dark:border-zinc-100 bg-zinc-50 dark:bg-zinc-900' : 'border-zinc-200 dark:border-zinc-800 hover:bg-zinc-50 dark:hover:bg-zinc-900/50'">
                    <div class="flex items-center justify-between gap-2">
                      <span class="font-mono font-semibold text-zinc-900 dark:text-zinc-100">{{ dp.projectId }} · {{ dp.projectName }}</span>
                      <fc-status-badge [status]="dp.alreadyOnboardedLocally ? 'Connected' : 'Pending'" [label]="dp.alreadyOnboardedLocally ? 'Already Onboarded' : dp.statusLabel"></fc-status-badge>
                    </div>
                    <div class="mt-1 font-mono text-[11px] text-zinc-500">
                      Origin: {{ dp.origin }} · Approved V2: {{ dp.approvedV2Count }} · Greenfield: {{ dp.greenfieldCount }}
                      @if (dp.totalTasks > 0) {
                        <span> · {{ dp.totalTasks }} tasks · {{ dp.totalDependencyLinks }} links · {{ dp.maxWaves }} waves</span>
                      }
                    </div>
                  </button>
                }
              </div>

              <div>
                <label class="block font-medium mb-1">Project ID (lowercase kebab-case)</label>
                <input name="wpid" [(ngModel)]="wiz.projectId" placeholder="todo-app" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
              </div>

              <div class="pt-2 flex justify-end gap-2">
                <button type="button" (click)="wizardOpen.set(false)" class="px-3.5 py-2 rounded border border-zinc-300 dark:border-zinc-700">Cancel</button>
                <button type="button" (click)="goToStep(2)" [disabled]="!wiz.projectId" class="px-3.5 py-2 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 font-medium disabled:opacity-50">Next: GitHub Source →</button>
              </div>
            </div>
          }

          <!-- STEP 2: GITHUB SOURCE -->
          @if (wizardStep() === 2) {
            <div class="space-y-3">
              <div class="grid grid-cols-2 gap-2">
                <button type="button" (click)="wiz.ghMode = 'create'" class="p-2 rounded border text-center" [class]="wiz.ghMode === 'create' ? 'border-zinc-900 dark:border-zinc-100 font-semibold bg-zinc-100 dark:bg-zinc-800' : 'border-zinc-200 dark:border-zinc-800'">Create New Repository</button>
                <button type="button" (click)="wiz.ghMode = 'link'" class="p-2 rounded border text-center" [class]="wiz.ghMode === 'link' ? 'border-zinc-900 dark:border-zinc-100 font-semibold bg-zinc-100 dark:bg-zinc-800' : 'border-zinc-200 dark:border-zinc-800'">Link Existing Repository</button>
              </div>

              @if (wiz.ghMode === 'link') {
                <div>
                  <label class="block font-medium mb-1">Canonical GitHub URL</label>
                  <input name="ghu" [(ngModel)]="wiz.ghRepoUrl" placeholder="https://github.com/org/repo" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
                </div>
              } @else {
                <div class="grid grid-cols-2 gap-3">
                  <div>
                    <label class="block font-medium mb-1">Owner / Org</label>
                    <input name="gho" [(ngModel)]="wiz.ghOwner" placeholder="huynhngocsonuit2000github" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
                  </div>
                  <div>
                    <label class="block font-medium mb-1">Repository Name</label>
                    <input name="ghr" [(ngModel)]="wiz.ghRepo" placeholder="todo-app" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
                  </div>
                </div>
              }

              <div class="grid grid-cols-3 gap-3">
                <div>
                  <label class="block font-medium mb-1">Visibility</label>
                  <select name="ghv" [(ngModel)]="wiz.ghVisibility" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900">
                    <option value="private">private</option>
                    <option value="public">public</option>
                  </select>
                </div>
                <div>
                  <label class="block font-medium mb-1">Default Branch</label>
                  <input name="ghb" [(ngModel)]="wiz.ghBranch" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
                </div>
                <div>
                  <label class="block font-medium mb-1">GitHub Credential</label>
                  <select name="ghc" [(ngModel)]="wiz.ghCredentialId" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900">
                    <option [ngValue]="null">None (public read)</option>
                    @for (c of credentials(); track c.id) {
                      <option [value]="c.id">{{ c.name }} ({{ c.username }})</option>
                    }
                  </select>
                </div>
              </div>

              @if (wiz.ghMode === 'create') {
                <label class="flex items-center gap-2">
                  <input type="checkbox" name="ghreadme" [(ngModel)]="wiz.ghInitializeReadme" /> Initialize repository with README (creates initial main HEAD)
                </label>
              }

              @if (ghVerified(); as gv) {
                <div class="p-3 rounded border border-emerald-200 dark:border-emerald-900 bg-emerald-50/60 dark:bg-emerald-950/30 font-mono text-[11px] space-y-0.5">
                  <div class="font-semibold text-emerald-700 dark:text-emerald-300">Verified Remote GitHub Identity</div>
                  <div>ID: {{ gv.numericId }} · Canonical: {{ gv.canonicalUrl }}</div>
                  <div>Branch: {{ gv.defaultBranch }} · HEAD: {{ gv.headSha }}</div>
                </div>
              }

              <div class="pt-2 flex justify-between gap-2">
                <button type="button" (click)="goToStep(1)" class="px-3.5 py-2 rounded border border-zinc-300 dark:border-zinc-700">← Back</button>
                <div class="flex gap-2">
                  <button type="button" (click)="verifyGitHubStep()" [disabled]="wizardBusy()" class="px-3.5 py-2 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">
                    {{ wizardBusy() ? 'Working...' : (wiz.ghMode === 'create' ? 'Create & Verify GitHub' : 'Verify GitHub') }}
                  </button>
                  <button type="button" (click)="goToStep(3)" [disabled]="!ghVerified()?.verified" class="px-3.5 py-2 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 font-medium disabled:opacity-50">Next: Jira Project →</button>
                </div>
              </div>
            </div>
          }

          <!-- STEP 3: JIRA PROJECT -->
          @if (wizardStep() === 3) {
            <div class="space-y-3">
              <div class="grid grid-cols-2 gap-2">
                <button type="button" (click)="wiz.jiraMode = 'create'" class="p-2 rounded border text-center" [class]="wiz.jiraMode === 'create' ? 'border-zinc-900 dark:border-zinc-100 font-semibold bg-zinc-100 dark:bg-zinc-800' : 'border-zinc-200 dark:border-zinc-800'">Create New Jira Project</button>
                <button type="button" (click)="wiz.jiraMode = 'link'" class="p-2 rounded border text-center" [class]="wiz.jiraMode === 'link' ? 'border-zinc-900 dark:border-zinc-100 font-semibold bg-zinc-100 dark:bg-zinc-800' : 'border-zinc-200 dark:border-zinc-800'">Link Existing Jira Project</button>
              </div>

              @if (wiz.jiraMode === 'link') {
                <div>
                  <label class="block font-medium mb-1">Jira Project Key or Browse URL</label>
                  <input name="jurl" [(ngModel)]="wiz.jiraUrlOrKey" placeholder="TODO or https://tenant.atlassian.net/browse/TODO" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
                </div>
              } @else {
                <div class="grid grid-cols-2 gap-3">
                  <div>
                    <label class="block font-medium mb-1">Jira Project Name</label>
                    <input name="jpn" [(ngModel)]="wiz.jiraProjectName" placeholder="Todo App" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
                  </div>
                  <div>
                    <label class="block font-medium mb-1">Jira Project Key</label>
                    <input name="jpk" [(ngModel)]="wiz.jiraProjectKey" placeholder="TODO" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono uppercase" />
                  </div>
                </div>
                <div class="grid grid-cols-2 gap-3">
                  <div>
                    <label class="block font-medium mb-1">Project Type / Template</label>
                    <select name="jpt" [(ngModel)]="wiz.jiraTemplateKey" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900">
                      <option value="">Default Software Template</option>
                      <option value="com.pyxis.greenhopper.jira:gh-simplified-agility-kanban">Team-managed Kanban</option>
                      <option value="com.pyxis.greenhopper.jira:gh-simplified-agility-scrum">Team-managed Scrum</option>
                      <option value="com.pyxis.greenhopper.jira:gh-scrum-template">Company-managed Scrum</option>
                    </select>
                  </div>
                  <div>
                    <label class="block font-medium mb-1">Lead Account ID (blank = current Jira user)</label>
                    <input name="jla" [(ngModel)]="wiz.jiraLeadAccountId" placeholder="Auto-resolve from /myself" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
                  </div>
                </div>
              }

              @if (jiraVerified(); as jv) {
                <div class="p-3 rounded border border-emerald-200 dark:border-emerald-900 bg-emerald-50/60 dark:bg-emerald-950/30 font-mono text-[11px] space-y-0.5">
                  <div class="font-semibold text-emerald-700 dark:text-emerald-300">Verified Jira Project Identity</div>
                  <div>Key: {{ jv.projectKey }} · ID: {{ jv.projectId }} · Name: {{ jv.projectName }}</div>
                  <div>Issue Types: {{ (jv.issueTypes || []).join(', ') || 'Default' }}</div>
                </div>
              }

              <div class="pt-2 flex justify-between gap-2">
                <button type="button" (click)="goToStep(2)" class="px-3.5 py-2 rounded border border-zinc-300 dark:border-zinc-700">← Back</button>
                <div class="flex gap-2">
                  <button type="button" (click)="verifyJiraStep()" [disabled]="wizardBusy()" class="px-3.5 py-2 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">
                    {{ wizardBusy() ? 'Working...' : (wiz.jiraMode === 'create' ? 'Create & Verify Jira' : 'Verify Jira') }}
                  </button>
                  <button type="button" (click)="goToStep(4)" [disabled]="!jiraVerified()?.verified" class="px-3.5 py-2 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 font-medium disabled:opacity-50">Next: Review →</button>
                </div>
              </div>
            </div>
          }

          <!-- STEP 4: REVIEW, WORKER CONFIG & EXPLICIT PUBLIC CONSENT -->
          @if (wizardStep() === 4) {
            <div class="space-y-3">
              <div class="grid grid-cols-3 gap-3">
                <div>
                  <label class="block font-medium mb-1">AI Provider</label>
                  <select name="wprov" [(ngModel)]="wiz.preferredProvider" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900">
                    <option value="">Any</option>
                    <option value="agy">agy</option>
                    <option value="codex">codex</option>
                  </select>
                </div>
                <div>
                  <label class="block font-medium mb-1">Worker Concurrency (0 = Auto)</label>
                  <input name="wmc" type="number" min="0" max="32" [(ngModel)]="wiz.maxConcurrency" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
                </div>
                <div>
                  <label class="block font-medium mb-1">Task Issue Type</label>
                  <input name="wtit" [(ngModel)]="wiz.taskIssueType" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
                </div>
              </div>

              <label class="flex items-center gap-2 p-2.5 rounded border border-amber-200 dark:border-amber-900 bg-amber-50/50 dark:bg-amber-950/30">
                <input type="checkbox" name="wen" [(ngModel)]="wiz.isExecutionEnabled" />
                <span><strong>Execution Enabled</strong> (recommended OFF until V2 approval & manual Jira review gate)</span>
              </label>

              <div class="p-3 rounded border border-zinc-200 dark:border-zinc-800 bg-zinc-50 dark:bg-zinc-950/40 space-y-1 font-mono text-[11px]">
                <div class="font-semibold text-zinc-700 dark:text-zinc-300">Operations Preview</div>
                <div>• Local Project: <strong>{{ wiz.projectId }}</strong> (execution={{ wiz.isExecutionEnabled }})</div>
                <div>• GitHub Source: {{ ghVerified()?.canonicalUrl }} (id={{ ghVerified()?.numericId }}, branch={{ ghVerified()?.defaultBranch }})</div>
                <div>• Jira Mapping: {{ jiraVerified()?.projectKey }} (id={{ jiraVerified()?.projectId }}, initial='{{ wiz.initialStatus }}', zero issues auto-created)</div>
              </div>

              <fieldset class="p-3 rounded border border-zinc-200 dark:border-zinc-800 space-y-2">
                <legend class="px-1 font-semibold">Deployment</legend>
                <label class="block font-medium">
                  Mode
                  <select name="onboarding-deployment" [(ngModel)]="wiz.deploymentMode"
                    class="mt-1 w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900">
                    <option value="None">None</option>
                    <option value="GitHubPages">GitHub Pages</option>
                    <option value="DockerCompose">Local Docker Compose</option>
                  </select>
                </label>
                @if (wiz.deploymentMode && wiz.deploymentMode !== 'None') {
                  <label class="block font-medium">Target branch
                    <input name="onboarding-deployment-branch" [(ngModel)]="wiz.deploymentBranch" [placeholder]="ghVerified()?.defaultBranch || wiz.ghBranch"
                      class="mt-1 w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
                  </label>
                  <label class="block font-medium">First deployment readiness files
                    <textarea name="onboarding-readiness" rows="2" [(ngModel)]="wiz.deploymentReadiness" placeholder="One repository-relative file per line"
                      class="mt-1 w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent"></textarea>
                  </label>
                  <label class="flex items-center gap-2">
                    <input type="checkbox" name="onboarding-target-authorization" [(ngModel)]="wiz.deploymentAuthorized" />
                    {{ wiz.deploymentMode === 'GitHubPages' ? 'Authorize Runner to configure GitHub Pages and publish this site' : 'Authorize deployment on the local Docker host' }}
                  </label>
                  <label class="flex items-center gap-2">
                    <input type="checkbox" name="onboarding-auto-bootstrap" [(ngModel)]="wiz.autoBootstrap" /> Prepare deployment files for the first deployable merge
                  </label>
                  <label class="flex items-center gap-2">
                    <input type="checkbox" name="onboarding-auto-deploy" [(ngModel)]="wiz.autoDeploy" /> Deploy subsequent merged changes automatically
                  </label>
                  <label class="flex items-center gap-2">
                    <input type="checkbox" name="onboarding-deployment-atlas" [(ngModel)]="wiz.publishDeploymentKnowledge" /> Publish deployment outcomes to Atlas
                  </label>
                  @if (wiz.publishDeploymentKnowledge) {
                    <label class="flex items-center gap-2">
                      <input type="checkbox" name="onboarding-deployment-atlas-url" [(ngModel)]="wiz.publishDeploymentUrl" /> Include the application URL in Atlas
                    </label>
                  }
                }
              </fieldset>
              <div class="p-3 rounded border border-zinc-200 dark:border-zinc-800 space-y-2">
                <div class="font-semibold">Explicit Public Knowledge Metadata Consent (docs/project-links/{{ wiz.projectId }}.json)</div>
                <label class="flex items-center gap-2">
                  <input type="checkbox" name="cpd" [(ngModel)]="wiz.allowPublicStatusDisclosure" /> Publish <code>onboarded</code> status (executionEligible stays <code>false</code>)
                </label>
                <label class="flex items-center gap-2" [class.opacity-50]="!wiz.allowPublicStatusDisclosure || wiz.ghVisibility === 'private'">
                  <input type="checkbox" name="cps" [(ngModel)]="wiz.allowPublicSourceUrl" [disabled]="!wiz.allowPublicStatusDisclosure || wiz.ghVisibility === 'private'" />
                  Disclose canonical public GitHub URL & branch (blocked for private repos)
                </label>
                <label class="flex items-center gap-2" [class.opacity-50]="!wiz.allowPublicStatusDisclosure">
                  <input type="checkbox" name="cpj" [(ngModel)]="wiz.allowPublicJiraUrl" [disabled]="!wiz.allowPublicStatusDisclosure" />
                  Disclose Jira Cloud browse URL (atlassian.net only)
                </label>
              </div>

              <div class="pt-2 flex justify-between gap-2">
                <button type="button" (click)="goToStep(3)" class="px-3.5 py-2 rounded border border-zinc-300 dark:border-zinc-700">← Back</button>
                <button type="button" (click)="submitWizardOnboarding()" [disabled]="wizardBusy()" class="px-4 py-2 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 font-medium">
                  {{ wizardBusy() ? 'Persisting...' : 'Create & Onboard Project' }}
                </button>
              </div>
            </div>
          }
        </div>
      </fc-detail-drawer>

      <!-- Execution Project Drawer (Quick Edit for existing projects) -->
      <fc-detail-drawer [open]="drawerOpen()" [title]="editingId ? 'Edit Project Config' : 'New Project Config'" subtitle="Execution Target" (close)="drawerOpen.set(false)">
        <form (ngSubmit)="save()" class="space-y-3 text-sm">
          @if (drawerError()) {
            <div class="p-2.5 rounded border border-rose-200 dark:border-rose-900 bg-rose-50 dark:bg-rose-950/40 text-xs text-rose-700 dark:text-rose-300">
              {{ drawerError() }}
            </div>
          }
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
              <label class="block text-xs font-medium mb-1">Max Concurrency (0 = Auto)</label>
              <input name="mc" type="number" min="0" max="32" [(ngModel)]="form.maxConcurrency" class="w-full px-3 py-2 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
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
  readonly drawerError = signal('');
  readonly wizardOpen = signal(false);
  readonly wizardStep = signal<1 | 2 | 3 | 4>(1);
  readonly wizardBusy = signal(false);
  readonly wizardError = signal('');
  readonly wizardInfo = signal('');
  readonly discovery = signal<any>(null);
  readonly outboxList = signal<any[]>([]);
  readonly jiraSyncOutboxList = signal<any[]>([]);
  readonly checkpointList = signal<any[]>([]);
  readonly failedSyncOutboxes = computed(() =>
    [...this.outboxList(), ...this.jiraSyncOutboxList()].filter(x => x.state !== 'Published')
  );
  readonly ghVerified = signal<any>(null);
  readonly jiraVerified = signal<any>(null);
  readonly mappingDrawerOpen = signal(false);
  readonly msg = signal('');
  editingId: string | null = null;
  editingMappingId: string | null = null;
  form: any = { name: '', projectKey: '', url: '', defaultBranch: 'main', preferredProvider: '', maxConcurrency: 0, credentialId: null, accessMode: 'public', isExecutionEnabled: false };
  wiz: any = {
    projectId: '',
    ghMode: 'create',
    ghRepoUrl: '',
    ghOwner: '',
    ghRepo: '',
    ghVisibility: 'private',
    ghBranch: 'main',
    ghCredentialId: null,
    ghInitializeReadme: true,
    jiraMode: 'create',
    jiraUrlOrKey: '',
    jiraProjectName: '',
    jiraProjectKey: '',
    jiraTemplateKey: '',
    jiraLeadAccountId: '',
    preferredProvider: '',
    maxConcurrency: 0,
    isExecutionEnabled: false,
    taskIssueType: 'Task',
    initialStatus: 'To Do',
    dependencyLinkType: 'Blocks',
    createParentEpic: false,
    allowPublicStatusDisclosure: false,
    allowPublicSourceUrl: false,
    allowPublicJiraUrl: false
  };
  mappingForm: any = { projectId: '', jiraProjectKey: '', epicIssueType: 'Epic', taskIssueType: 'Task', dependencyLinkType: 'Blocks', initialStatus: 'To Do', readyForAiLabel: 'ready-for-ai', correlationFieldId: '', createParentEpic: false, isActive: true };

  ngOnInit() {
    this.load();
    this.loadDiscovery();
  }

  async loadDiscovery(refresh = false) {
    this.wizardBusy.set(true);
    try {
      const d = await this.api.discoverOnboarding(refresh);
      this.discovery.set(d);
      this.outboxList.set(d?.metadataOutbox || []);
      this.jiraSyncOutboxList.set(d?.jiraSyncOutbox || []);
      this.checkpointList.set(d?.checkpoints || []);
      if (this.wizardError().startsWith('Discovery failed:')) this.wizardError.set('');
    } catch (e: any) {
      const errText = e?.error?.error || e?.message || 'Unknown discovery error';
      this.wizardError.set(`Discovery failed: ${errText}`);
    } finally {
      this.wizardBusy.set(false);
    }
  }

  openWizard() {
    this.wizardStep.set(1);
    this.wizardError.set('');
    this.wizardInfo.set('');
    this.ghVerified.set(null);
    this.jiraVerified.set(null);
    this.wiz = {
      projectId: '',
      ghMode: 'create',
      ghRepoUrl: '',
      ghOwner: this.discovery()?.source?.repoOwner || '',
      ghRepo: '',
      ghVisibility: 'private',
      ghBranch: 'main',
      ghCredentialId: this.credentials()?.[0]?.id || null,
      ghInitializeReadme: true,
      jiraMode: 'create',
      jiraUrlOrKey: '',
      jiraProjectName: '',
      jiraProjectKey: '',
      jiraTemplateKey: '',
      jiraLeadAccountId: '',
      preferredProvider: '',
      maxConcurrency: 0,
      isExecutionEnabled: false,
      taskIssueType: 'Task',
      initialStatus: 'To Do',
      dependencyLinkType: 'Blocks',
      createParentEpic: false,
      allowPublicStatusDisclosure: false,
      allowPublicSourceUrl: false,
      allowPublicJiraUrl: false,
      deploymentMode: 'None',
      deploymentBranch: '',
      deploymentReadiness: '',
      deploymentAuthorized: false,
      autoBootstrap: false,
      autoDeploy: false,
      publishDeploymentKnowledge: false,
      publishDeploymentUrl: false
    };
    this.wizardOpen.set(true);
    this.loadDiscovery();
  }

  selectDiscoveredProject(dp: any) {
    if (dp.alreadyOnboardedLocally) return;
    this.wiz.projectId = dp.projectId;
    this.wiz.ghRepo = dp.projectId;
    this.wiz.jiraProjectName = dp.projectName || dp.projectId;
    this.wiz.jiraProjectKey = dp.projectId.replace(/[^a-zA-Z0-9]/g, '').toUpperCase().slice(0, 8);
    if (dp.registeredSourceUrl) {
      this.wiz.ghMode = 'link';
      this.wiz.ghRepoUrl = dp.registeredSourceUrl;
      this.wiz.ghBranch = dp.registeredBranch || 'main';
    }
  }

  goToStep(step: 1 | 2 | 3 | 4) {
    this.wizardError.set('');
    this.wizardInfo.set('');
    this.wizardStep.set(step);
  }

  async verifyGitHubStep() {
    this.wizardBusy.set(true);
    this.wizardError.set('');
    this.wizardInfo.set('');
    try {
      const res = await this.api.verifyOrCreateGitHubOnboarding({
        projectId: this.wiz.projectId,
        mode: this.wiz.ghMode,
        repoUrl: this.wiz.ghMode === 'link' ? this.wiz.ghRepoUrl : null,
        owner: this.wiz.ghOwner,
        repo: this.wiz.ghRepo || this.wiz.projectId,
        visibility: this.wiz.ghVisibility,
        branch: this.wiz.ghBranch,
        credentialId: this.wiz.ghCredentialId,
        initializeReadme: this.wiz.ghInitializeReadme
      });
      if (res.verified) {
        this.ghVerified.set(res);
        this.wizardInfo.set(res.detail);
      } else {
        this.wizardError.set(res.detail || 'GitHub verification failed.');
      }
    } catch (err: any) {
      this.wizardError.set(err?.error?.error || err?.message || 'GitHub verification failed.');
    } finally {
      this.wizardBusy.set(false);
    }
  }

  async verifyJiraStep() {
    this.wizardBusy.set(true);
    this.wizardError.set('');
    this.wizardInfo.set('');
    try {
      const res = await this.api.verifyOrCreateJiraOnboarding({
        projectId: this.wiz.projectId,
        mode: this.wiz.jiraMode,
        jiraUrlOrKey: this.wiz.jiraMode === 'link' ? this.wiz.jiraUrlOrKey : null,
        projectName: this.wiz.jiraProjectName,
        projectKey: this.wiz.jiraMode === 'create' ? this.wiz.jiraProjectKey : null,
        templateKey: this.wiz.jiraTemplateKey || null,
        leadAccountId: this.wiz.jiraLeadAccountId || null
      });
      if (res.verified) {
        this.jiraVerified.set(res);
        this.wizardInfo.set(res.detail);
      } else {
        this.wizardError.set(res.detail || 'Jira verification failed.');
      }
    } catch (err: any) {
      this.wizardError.set(err?.error?.error || err?.message || 'Jira verification failed.');
    } finally {
      this.wizardBusy.set(false);
    }
  }

  async submitWizardOnboarding() {
    this.wizardBusy.set(true);
    this.wizardError.set('');
    try {
      const res = await this.api.completeOnboarding({
        projectId: this.wiz.projectId,
        knowledgeSourceId: this.discovery()?.source?.id || null,
        preferredProvider: this.wiz.preferredProvider || null,
        maxConcurrency: this.wiz.maxConcurrency,
        isExecutionEnabled: !!this.wiz.isExecutionEnabled,
        taskIssueType: this.wiz.taskIssueType,
        initialStatus: this.wiz.initialStatus,
        dependencyLinkType: this.wiz.dependencyLinkType,
        createParentEpic: !!this.wiz.createParentEpic,
        allowPublicStatusDisclosure: !!this.wiz.allowPublicStatusDisclosure,
        allowPublicSourceUrl: !!this.wiz.allowPublicSourceUrl,
        allowPublicJiraUrl: !!this.wiz.allowPublicJiraUrl,
        deployment: this.wiz.deploymentMode && this.wiz.deploymentMode !== 'None' ? {
          mode: this.wiz.deploymentMode,
          sourceBranch: this.wiz.deploymentBranch?.trim() || null,
          targetAuthorized: !!this.wiz.deploymentAuthorized,
          autoBootstrap: !!this.wiz.autoBootstrap,
          autoDeploy: !!this.wiz.autoDeploy,
          readinessFiles: (this.wiz.deploymentReadiness || '').split(/\r?\n/).map((path: string) => path.trim()).filter(Boolean),
          publishKnowledge: !!this.wiz.publishDeploymentKnowledge,
          publishUrl: !!this.wiz.publishDeploymentUrl
        } : null
      });
      this.wizardOpen.set(false);
      this.msg.set(res.detail || 'Project onboarded.');
      await Promise.all([this.load(), this.loadDiscovery()]);
    } catch (err: any) {
      this.wizardError.set(err?.error?.error || err?.message || 'Failed completing onboarding.');
    } finally {
      this.wizardBusy.set(false);
    }
  }

  async syncMetadataNow(projectId: string) {
    try {
      const res = await this.api.syncProjectMetadata(projectId);
      this.msg.set(res.detail || 'Metadata synced.');
      await this.loadDiscovery();
    } catch (err: any) {
      this.msg.set(err?.error?.error || err?.message || 'Metadata sync failed.');
    }
  }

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
    this.drawerError.set('');
    this.form = { name: '', projectKey: '', url: '', defaultBranch: 'main', preferredProvider: '', maxConcurrency: 0, credentialId: null, accessMode: 'public', isExecutionEnabled: true };
    this.drawerOpen.set(true);
  }

  edit(p: any) {
    this.editingId = p.id;
    this.drawerError.set('');
    this.form = { ...p };
    this.drawerOpen.set(true);
  }

  async save() {
    this.drawerError.set('');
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
      const errMsg = err?.error?.error || err?.message || 'Failed to save project.';
      this.drawerError.set(errMsg);
      this.msg.set(errMsg);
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
