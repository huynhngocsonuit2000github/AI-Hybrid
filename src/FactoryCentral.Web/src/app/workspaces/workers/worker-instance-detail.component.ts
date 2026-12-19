import { Component, ElementRef, OnDestroy, OnInit, ViewChild, computed, inject, signal } from '@angular/core';
import { DatePipe, DecimalPipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { Subscription } from 'rxjs';
import { Terminal } from '@xterm/xterm';
import { FitAddon } from '@xterm/addon-fit';
import { ApiService } from '../../core/api.service';
import { RealtimeService } from '../../core/realtime.service';
import { AiAccountDto, PoolWorkerView } from '../../core/models';
import { DetailDrawerComponent } from '../../shared/detail-drawer.component';
import { StatusBadgeComponent } from '../../shared/status-badge.component';

type DetailTab = 'overview' | 'terminal' | 'logs' | 'accounts' | 'environment' | 'quota' | 'files';

@Component({
  selector: 'fc-worker-instance-detail',
  standalone: true,
  imports: [DatePipe, DecimalPipe, FormsModule, RouterLink, DetailDrawerComponent, StatusBadgeComponent],
  template: `
    <div class="space-y-5">
      <!-- Top Breadcrumb & Header -->
      <div class="flex flex-wrap items-start justify-between gap-4">
        <div class="space-y-1">
          <div class="flex items-center gap-2 text-xs text-zinc-500">
            <a routerLink="/workers/instances" class="hover:text-zinc-900 dark:hover:text-zinc-100">← Worker Instances</a>
            <span>/</span>
            <span class="font-mono">{{ worker()?.displayName || workerId() }}</span>
          </div>
          @if (worker(); as w) {
            <div class="flex flex-wrap items-center gap-2.5">
              <h1 class="text-xl font-semibold tracking-tight">{{ w.displayName }}</h1>
              <fc-status-badge [status]="w.runtimeState"></fc-status-badge>
              <fc-status-badge [status]="w.authState" [label]="'AI: ' + w.authState"></fc-status-badge>
              @if (poolEntry(); as pe) {
                @if (pe.worker.isDraining) {
                  <fc-status-badge status="Draining" label="Pool: Draining"></fc-status-badge>
                } @else if (pe.worker.isPaused) {
                  <fc-status-badge status="Paused" label="Pool: Paused"></fc-status-badge>
                  @if (pe.worker.pausedReason) {
                    <span class="text-[11px] text-amber-600 dark:text-amber-400">{{ pe.worker.pausedReason }}</span>
                  }
                } @else if (!pe.worker.schedulingEnabled) {
                  <fc-status-badge status="Stopped" label="Pool: Disabled"></fc-status-badge>
                } @else if (w.runtimeState !== 'Running' || w.authState !== 'Authenticated') {
                  <fc-status-badge status="Warning" [label]="w.runtimeState !== 'Running' ? 'Pool: Runtime Offline' : 'Pool: Auth Unknown'"></fc-status-badge>
                } @else {
                  <fc-status-badge status="Ready" label="Pool: Dispatch Ready"></fc-status-badge>
                }
              } @else {
                <span class="px-2 py-0.5 rounded text-[11px] border border-zinc-200 dark:border-zinc-800 text-zinc-500">Not in Pool</span>
              }
            </div>
            <p class="text-xs text-zinc-500 font-mono">
              {{ w.provider }} · {{ w.templateName || 'custom blueprint' }}@if (w.templateVersion) { v{{ w.templateVersion }} } · {{ w.configuredImage }}
            </p>
          }
        </div>

        @if (worker(); as w) {
          <div class="flex flex-wrap items-center gap-1.5 text-xs">
            <button type="button" (click)="refreshAll()" class="px-2.5 py-1.5 rounded border border-zinc-200 dark:border-zinc-800 hover:bg-zinc-100 dark:hover:bg-zinc-900">Refresh</button>
            <button type="button" (click)="renameWorker()" class="px-2.5 py-1.5 rounded border border-zinc-200 dark:border-zinc-800 hover:bg-zinc-100 dark:hover:bg-zinc-900">Rename</button>
            @if (w.runtimeState !== 'Running') {
              <button type="button" (click)="startWorker()" class="px-2.5 py-1.5 rounded bg-emerald-600 text-white hover:bg-emerald-700 font-medium">Start</button>
            } @else {
              <button type="button" (click)="stopWorker()" class="px-2.5 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-900">Stop</button>
            }
            <button type="button" (click)="restartWorker()" class="px-2.5 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-900">Restart</button>
            <button type="button" (click)="probeAuth()" class="px-2.5 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-900">Probe Auth</button>
            @if (!poolEntry()) {
              <button type="button" (click)="registerToPool()" class="px-2.5 py-1.5 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 font-medium">Add to Pool</button>
            } @else {
              <button type="button" (click)="togglePoolPause()" class="px-2.5 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-900">
                {{ poolEntry()?.worker?.isPaused ? 'Resume Pool' : 'Pause Pool' }}
              </button>
            }
            <button type="button" (click)="deleteWorker()" class="px-2.5 py-1.5 rounded border border-rose-200 dark:border-rose-900 text-rose-600 dark:text-rose-400 hover:bg-rose-50 dark:hover:bg-rose-950/30">Delete</button>
          </div>
        }
      </div>

      @if (feedback()) {
        <div class="px-3.5 py-2 rounded text-xs border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900 flex items-center justify-between">
          <span>{{ feedback() }}</span>
          <button type="button" (click)="feedback.set('')" class="text-zinc-400 hover:text-zinc-700">✕</button>
        </div>
      }

      @if (loading() && !worker()) {
        <div class="p-8 text-center text-xs text-zinc-500 border border-zinc-200 dark:border-zinc-800 rounded-lg">Loading worker telemetry...</div>
      } @else if (worker(); as w) {
        <!-- Telemetry & Spec Strip -->
        <div class="grid grid-cols-2 lg:grid-cols-4 gap-3 text-xs">
          <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-1.5">
            <div class="flex items-center justify-between text-[11px] uppercase text-zinc-500">
              <span>CPU Telemetry</span>
              <span class="font-mono">{{ w.cpuLimit }} vCPU cap</span>
            </div>
            <div class="text-xl font-mono font-semibold">
              @if (w.metrics && w.metrics.cpuPercent !== null && w.metrics.cpuPercent !== undefined) {
                {{ w.metrics.cpuPercent | number:'1.1-1' }}%
              } @else {
                <span class="text-zinc-400 text-sm">{{ w.runtimeState === 'Running' ? 'Idle / Sampling' : 'Offline' }}</span>
              }
            </div>
            <div class="w-full h-1.5 rounded bg-zinc-100 dark:bg-zinc-800 overflow-hidden">
              <div class="h-full bg-zinc-900 dark:bg-zinc-100 transition-all" [style.width.%]="cpuBarWidth()"></div>
            </div>
          </div>

          <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-1.5">
            <div class="flex items-center justify-between text-[11px] uppercase text-zinc-500">
              <span>Memory</span>
              <span class="font-mono">{{ w.memoryMiB }} MiB cap</span>
            </div>
            <div class="text-xl font-mono font-semibold">
              @if (w.metrics && w.metrics.memoryUsageBytes) {
                {{ (w.metrics.memoryUsageBytes / (1024 * 1024)) | number:'1.0-0' }} MiB
              } @else {
                <span class="text-zinc-400 text-sm">-</span>
              }
            </div>
            <div class="w-full h-1.5 rounded bg-zinc-100 dark:bg-zinc-800 overflow-hidden">
              <div class="h-full bg-sky-600 transition-all" [style.width.%]="memBarWidth()"></div>
            </div>
          </div>

          <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-1">
            <div class="text-[11px] uppercase text-zinc-500">Execution Lease</div>
            <div class="text-sm font-mono font-medium pt-0.5">
              @if (w.activeClaim) {
                <span class="text-sky-600 dark:text-sky-400">{{ w.activeClaim.ownerKind }}:{{ w.activeClaim.ownerId.slice(0, 8) }}</span>
              } @else {
                <span class="text-emerald-600 dark:text-emerald-400">Available / Unclaimed</span>
              }
            </div>
            <div class="text-[11px] text-zinc-500 font-mono truncate">
              {{ w.safeAccountLabel ? ('Account: ' + w.safeAccountLabel) : 'No probed account label' }}
            </div>
          </div>

          <div class="p-3.5 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-1">
            <div class="text-[11px] uppercase text-zinc-500">SSH & Network</div>
            <div class="text-sm font-mono font-medium pt-0.5 truncate">
              {{ w.sshEnabled ? ((w.networkAlias || w.displayName) + ':' + w.sshInternalPort) : 'SSH Disabled' }}
            </div>
            <div class="text-[11px] text-zinc-500 font-mono truncate">
              Host port: {{ w.sshHostPort || '-' }} · Net: {{ w.networkName || 'bridge' }}
            </div>
          </div>
        </div>

        @if (w.lastError) {
          <div class="p-3 rounded-lg border border-rose-200 dark:border-rose-900 bg-rose-50 dark:bg-rose-950/40 text-xs text-rose-700 dark:text-rose-300 font-mono">
            Last Error: {{ w.lastError }}
          </div>
        }

        <!-- Tab Navigation -->
        <div class="border-b border-zinc-200 dark:border-zinc-800 flex flex-wrap gap-1">
          @for (tab of tabs; track tab.id) {
            <button type="button" (click)="selectTab(tab.id)"
                    class="px-3.5 py-2 text-xs font-medium border-b-2 transition-colors -mb-px"
                    [class]="activeTab() === tab.id
                      ? 'border-zinc-900 dark:border-zinc-100 text-zinc-900 dark:text-zinc-100'
                      : 'border-transparent text-zinc-500 hover:text-zinc-800 dark:hover:text-zinc-300'">
              {{ tab.label }}
              @if (tab.id === 'accounts') {
                <span class="ml-1 font-mono text-[10px] px-1.5 py-0.5 rounded bg-zinc-100 dark:bg-zinc-800">{{ linkedAccounts().length }}</span>
              }
            </button>
          }
        </div>

        <!-- TAB: OVERVIEW & CONNECTIVITY -->
        @if (activeTab() === 'overview') {
          <div class="grid grid-cols-1 lg:grid-cols-2 gap-4 text-xs">
            <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-2.5">
              <div class="font-semibold uppercase tracking-wider text-[11px] text-zinc-500">Container Blueprint & Persistent Volumes</div>
              <div class="grid grid-cols-2 gap-y-2 gap-x-4 font-mono text-[11px]">
                <div class="text-zinc-500">Worker ID</div><div class="truncate">{{ w.id }}</div>
                <div class="text-zinc-500">Container ID</div><div class="truncate">{{ w.containerId || '-' }}</div>
                <div class="text-zinc-500">Linux User / Shell</div><div>{{ w.linuxUser }} · {{ w.shell }}</div>
                <div class="text-zinc-500">Restart Policy</div><div>{{ w.restartPolicy }} · rev {{ w.revision }}</div>
                <div class="text-zinc-500">Workspace Volume</div><div class="truncate">{{ w.workspaceVolumeName }}</div>
                <div class="text-zinc-500">Auth Volume</div><div class="truncate">{{ w.authVolumeName }}</div>
                <div class="text-zinc-500">Workspace Path</div><div>{{ w.logicalWorkspacePath }}</div>
                <div class="text-zinc-500">Last Heartbeat</div><div>{{ w.updatedAtUtc | date:'medium' }}</div>
              </div>
            </div>

            <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-3">
              <div class="flex items-center justify-between">
                <div class="font-semibold uppercase tracking-wider text-[11px] text-zinc-500">SSH & Runner Connectivity</div>
                <div class="flex flex-wrap gap-1.5">
                  <button type="button" (click)="testConnectivity()" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Test SSH</button>
                  <button type="button" (click)="rotateSshKey()" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Rotate Key</button>
                  <button type="button" (click)="exportConfig(false)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Export Config</button>
                  <button type="button" (click)="exportConfig(true)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Bundle</button>
                </div>
              </div>
              @if (connection(); as c) {
                <div class="space-y-2 font-mono text-[11px]">
                  <div class="flex justify-between"><span class="text-zinc-500">SSH Status</span><fc-status-badge [status]="c.sshStatus"></fc-status-badge></div>
                  <div class="flex justify-between"><span class="text-zinc-500">Host Fingerprint</span><span class="truncate max-w-xs">{{ c.hostFingerprint || 'Pending handshake' }}</span></div>
                  @if (c.dockerNetworkSshCommand) {
                    <div>
                      <div class="text-zinc-500 mb-0.5">Docker Network SSH</div>
                      <div class="p-2 rounded bg-zinc-100 dark:bg-zinc-950 border border-zinc-200 dark:border-zinc-800 select-all break-all">{{ c.dockerNetworkSshCommand }}</div>
                    </div>
                  }
                  @if (c.hostLoopbackSshCommand) {
                    <div>
                      <div class="text-zinc-500 mb-0.5">Host Loopback SSH</div>
                      <div class="p-2 rounded bg-zinc-100 dark:bg-zinc-950 border border-zinc-200 dark:border-zinc-800 select-all break-all">{{ c.hostLoopbackSshCommand }}</div>
                    </div>
                  }
                </div>
              }
              @if (exportedJson()) {
                <pre class="p-3 rounded bg-zinc-950 text-zinc-200 font-mono text-[11px] overflow-x-auto max-h-56">{{ exportedJson() }}</pre>
              }
            </div>
          </div>

          <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
            <div class="px-4 py-2.5 border-b border-zinc-200 dark:border-zinc-800 text-xs font-semibold">Recent Lifecycle Operations</div>
            <table class="w-full text-left border-collapse text-xs">
              <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
                <tr>
                  <th class="px-4 py-2">Operation</th>
                  <th class="px-4 py-2">Status</th>
                  <th class="px-4 py-2">Detail</th>
                  <th class="px-4 py-2">Timestamp</th>
                </tr>
              </thead>
              <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
                @for (op of operations(); track op.id) {
                  <tr>
                    <td class="px-4 py-2 font-mono">{{ op.operationType }}</td>
                    <td class="px-4 py-2"><fc-status-badge [status]="op.status"></fc-status-badge></td>
                    <td class="px-4 py-2 text-zinc-500 truncate max-w-md">{{ op.errorDetail || op.diagnostic || 'OK' }}</td>
                    <td class="px-4 py-2 font-mono text-[11px] text-zinc-500">{{ op.createdAtUtc | date:'short' }}</td>
                  </tr>
                } @empty {
                  <tr><td colspan="4" class="px-4 py-5 text-center text-zinc-500">No operations recorded yet.</td></tr>
                }
              </tbody>
            </table>
          </div>
        }

        <!-- TAB: LIVE PTY TERMINAL -->
        @if (activeTab() === 'terminal') {
          <div class="space-y-2.5 text-xs">
            <div class="flex flex-wrap items-center justify-between gap-2">
              <div class="flex items-center gap-2">
                <fc-status-badge [status]="terminalState()" [label]="'PTY: ' + terminalState()"></fc-status-badge>
                <span class="text-zinc-500">Interactive Docker exec shell. Automated scheduling leases pause while this terminal is attached.</span>
              </div>
              <div class="flex gap-1.5">
                <button type="button" (click)="connectTerminal()" class="px-2.5 py-1 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Reconnect</button>
                <button type="button" (click)="clearTerminal()" class="px-2.5 py-1 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Clear</button>
              </div>
            </div>
            @if (w.runtimeState !== 'Running') {
              <div class="p-6 rounded-lg border border-amber-200 dark:border-amber-900 bg-amber-50 dark:bg-amber-950/30 text-amber-800 dark:text-amber-200 text-center">
                Worker container is <strong>{{ w.runtimeState }}</strong>. Start the worker to attach a live PTY terminal.
              </div>
            } @else {
              <div #terminalHost class="h-[520px] w-full rounded-lg bg-zinc-950 border border-zinc-800 overflow-hidden p-2"></div>
            }
          </div>
        }

        <!-- TAB: CONTAINER LOGS -->
        @if (activeTab() === 'logs') {
          <div class="space-y-3 text-xs">
            <div class="flex flex-wrap items-center justify-between gap-2">
              <div class="flex items-center gap-2">
                <input [ngModel]="logFilter()" (ngModelChange)="logFilter.set($event)" placeholder="Filter log lines..."
                       class="w-64 px-3 py-1.5 rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900" />
                <select [ngModel]="logStream()" (ngModelChange)="logStream.set($event)"
                        class="px-2.5 py-1.5 rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">
                  <option value="all">stdout + stderr</option>
                  <option value="stdout">stdout only</option>
                  <option value="stderr">stderr only</option>
                </select>
              </div>
              <div class="flex gap-1.5">
                <button type="button" (click)="loadLogs()" class="px-2.5 py-1.5 rounded border border-zinc-200 dark:border-zinc-800">Refresh Logs</button>
                <button type="button" (click)="copyLogs()" class="px-2.5 py-1.5 rounded border border-zinc-200 dark:border-zinc-800">Copy</button>
              </div>
            </div>
            <pre class="p-4 rounded-lg bg-zinc-950 text-zinc-200 font-mono text-[11px] h-[520px] overflow-auto whitespace-pre-wrap border border-zinc-800">{{ filteredLogs() || 'No container logs.' }}</pre>
          </div>
        }

        <!-- TAB: AI ACCOUNTS & AUTH -->
        @if (activeTab() === 'accounts') {
          <div class="space-y-4 text-xs">
            <div class="flex flex-wrap items-center justify-between gap-3">
              <div>
                <div class="font-semibold text-sm">Linked AI Accounts</div>
                <div class="text-zinc-500">Accounts associated with {{ w.displayName }}'s isolated auth volume ({{ w.authVolumeName }}). Tokens never leave the container.</div>
              </div>
              <div class="flex flex-wrap items-center gap-2">
                @if (unlinkedAccounts().length > 0) {
                  <select [(ngModel)]="linkAccountId" class="px-2.5 py-1.5 rounded border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900">
                    @for (a of unlinkedAccounts(); track a.id) {
                      <option [value]="a.id">{{ a.displayName }} ({{ a.provider }})</option>
                    }
                  </select>
                  <button type="button" (click)="linkExistingAccount()" class="px-2.5 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">Link Account</button>
                }
                <button type="button" (click)="openNewAccount()" class="px-3 py-1.5 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 font-medium">+ New Account for Worker</button>
              </div>
            </div>

            <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
              <table class="w-full text-left border-collapse text-xs">
                <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
                  <tr>
                    <th class="px-4 py-2.5 font-medium">Account</th>
                    <th class="px-4 py-2.5 font-medium">Provider / Model</th>
                    <th class="px-4 py-2.5 font-medium">Auth & Availability</th>
                    <th class="px-4 py-2.5 font-medium">Concurrency</th>
                    <th class="px-4 py-2.5 font-medium text-right">Actions</th>
                  </tr>
                </thead>
                <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
                  @for (a of linkedAccounts(); track a.id) {
                    <tr>
                      <td class="px-4 py-2.5">
                        <div class="font-medium">{{ a.displayName }}</div>
                        <div class="text-[11px] font-mono text-zinc-500">{{ a.accountEmail || 'unlinked email' }} · {{ a.subscriptionType || 'standard' }}</div>
                      </td>
                      <td class="px-4 py-2.5 font-mono text-[11px]">{{ a.provider }} / {{ a.defaultModel || 'default' }}</td>
                      <td class="px-4 py-2.5 space-x-1">
                        <fc-status-badge [status]="a.authStatus"></fc-status-badge>
                        @if (a.cooldownUntilUtc) {
                          <fc-status-badge status="Cooldown"></fc-status-badge>
                        }
                      </td>
                      <td class="px-4 py-2.5 font-mono">{{ a.activeExecutions }} / {{ a.maxConcurrentExecutions }}</td>
                      <td class="px-4 py-2.5 text-right space-x-1.5 whitespace-nowrap">
                        <button type="button" (click)="verifyAccount(a)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">Verify</button>
                        @if (a.cooldownUntilUtc) {
                          <button type="button" (click)="clearCooldown(a)" class="px-2 py-1 rounded border border-amber-300 text-amber-700 dark:text-amber-300">Clear Cooldown</button>
                        }
                        <button type="button" (click)="editAccount(a)" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">Edit</button>
                        <button type="button" (click)="unlinkAccount(a)" class="px-2 py-1 rounded border border-rose-200 dark:border-rose-900 text-rose-600 dark:text-rose-400">Unlink</button>
                      </td>
                    </tr>
                  } @empty {
                    <tr><td colspan="5" class="px-4 py-6 text-center text-zinc-500">No AI accounts linked to {{ w.displayName }} yet. Link an existing account or create one above.</td></tr>
                  }
                </tbody>
              </table>
            </div>
          </div>
        }

        <!-- TAB: ENVIRONMENT & TOOLS -->
        @if (activeTab() === 'environment') {
          <div class="space-y-4 text-xs">
            @if (env(); as e) {
              <div class="grid grid-cols-1 lg:grid-cols-2 gap-4">
                <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-2">
                  <div class="font-semibold uppercase tracking-wider text-[11px] text-zinc-500">Runtime Context & Secret Masks</div>
                  <div class="flex justify-between"><span class="text-zinc-500">Linux User / Observed</span><span class="font-mono">{{ e.linuxUser }} ({{ e.observedUser || '-' }})</span></div>
                  <div class="flex justify-between"><span class="text-zinc-500">Observed HOME</span><span class="font-mono">{{ e.observedHome || '-' }}</span></div>
                  <div class="flex justify-between"><span class="text-zinc-500">Auth Context Aligned</span><fc-status-badge [status]="e.authContextAligned ? 'Ok' : 'Warning'"></fc-status-badge></div>
                  <div class="flex justify-between"><span class="text-zinc-500">Auth Mount Path</span><span class="font-mono">{{ e.authPath }}</span></div>
                  @if (e.secretReferences?.length > 0) {
                    <div class="pt-2 border-t border-zinc-200 dark:border-zinc-800 space-y-1">
                      <div class="text-[11px] font-medium text-zinc-500">Masked Secret References</div>
                      @for (sr of e.secretReferences; track sr.name) {
                        <div class="flex justify-between font-mono text-[11px]">
                          <span>{{ sr.name }} ({{ sr.source }})</span>
                          <span class="text-zinc-400">{{ sr.maskedValue }}</span>
                        </div>
                      }
                    </div>
                  }
                </div>

                <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-2">
                  <div class="font-semibold uppercase tracking-wider text-[11px] text-zinc-500">Observed Toolchains</div>
                  @for (t of e.toolchains; track t.id) {
                    <div class="flex items-center justify-between py-1 border-b border-zinc-100 dark:border-zinc-800 last:border-0">
                      <div>
                        <span class="font-medium">{{ t.name }}</span>
                        @if (t.binaryPath) {
                          <span class="ml-2 font-mono text-[10px] text-zinc-400">{{ t.binaryPath }}</span>
                        }
                      </div>
                      <div class="flex items-center gap-2">
                        <span class="font-mono text-[11px]">{{ t.version || '-' }}</span>
                        <fc-status-badge [status]="t.status === 'installed' ? 'Ok' : 'Warning'" [label]="t.status"></fc-status-badge>
                      </div>
                    </div>
                  }
                </div>
              </div>

              @if (envEntries(e.environmentVariables).length > 0) {
                <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-2">
                  <div class="font-semibold uppercase tracking-wider text-[11px] text-zinc-500">Environment Variables (Sanitized)</div>
                  <div class="grid grid-cols-1 md:grid-cols-2 gap-1.5 font-mono text-[11px]">
                    @for (kv of envEntries(e.environmentVariables); track kv.key) {
                      <div class="px-2.5 py-1 rounded bg-zinc-50 dark:bg-zinc-950 border border-zinc-200 dark:border-zinc-800 flex justify-between gap-2">
                        <span class="text-zinc-500">{{ kv.key }}</span>
                        <span class="truncate">{{ kv.value }}</span>
                      </div>
                    }
                  </div>
                </div>
              }
            } @else {
              <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 text-zinc-500">Environment probe unavailable (worker may be stopped).</div>
            }

            <div class="p-4 rounded-lg border border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-900/60 space-y-3">
              <div class="font-semibold uppercase tracking-wider text-[11px] text-zinc-500">Approved Toolchain Catalog (Install to {{ w.displayName }})</div>
              <div class="grid grid-cols-1 md:grid-cols-3 gap-2">
                @for (pkg of catalog(); track pkg.id) {
                  <div class="p-3 rounded border border-zinc-200 dark:border-zinc-800 flex items-center justify-between gap-2">
                    <div>
                      <div class="font-medium">{{ pkg.name }}</div>
                      <div class="text-[11px] text-zinc-500">{{ pkg.category }}</div>
                    </div>
                    <button type="button" (click)="installPackage(pkg.id)"
                            class="px-2.5 py-1 rounded border border-zinc-300 dark:border-zinc-700 hover:bg-zinc-100 dark:hover:bg-zinc-800">
                      Install
                    </button>
                  </div>
                }
              </div>
            </div>
          </div>
        }

        <!-- TAB: USAGE & QUOTA -->
        @if (activeTab() === 'quota') {
          <div class="space-y-4 text-xs">
            @if (quotaData(); as q) {
              <div class="px-3.5 py-2.5 rounded border border-zinc-200 dark:border-zinc-800 bg-zinc-50 dark:bg-zinc-900 text-zinc-600 dark:text-zinc-300">
                {{ q.note }}
              </div>
              <div class="border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
                <div class="px-4 py-2.5 border-b border-zinc-200 dark:border-zinc-800 flex items-center justify-between">
                  <span class="font-semibold">Quota & Usage for {{ w.displayName }}</span>
                  <label class="flex items-center gap-1.5 text-[11px] text-zinc-500">
                    <input type="checkbox" [ngModel]="showAllQuotaAccounts()" (ngModelChange)="showAllQuotaAccounts.set($event)" />
                    Include unlinked cluster accounts
                  </label>
                </div>
                <table class="w-full text-left border-collapse text-xs">
                  <thead class="bg-zinc-50 dark:bg-zinc-900 border-b border-zinc-200 dark:border-zinc-800 text-zinc-500 uppercase text-[11px]">
                    <tr>
                      <th class="px-4 py-2">Account</th>
                      <th class="px-4 py-2">Telemetry Source</th>
                      <th class="px-4 py-2">Remaining Quota</th>
                      <th class="px-4 py-2">24h Measured Usage</th>
                      <th class="px-4 py-2">Rate Limit / Cooldown</th>
                    </tr>
                  </thead>
                  <tbody class="divide-y divide-zinc-200 dark:divide-zinc-800">
                    @for (a of filteredQuotaAccounts(); track a.id) {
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
                          {{ a.usage24h.requestCount }} req · {{ (a.usage24h.inputTokens + a.usage24h.outputTokens) | number }} tok
                        </td>
                        <td class="px-4 py-2.5">
                          <fc-status-badge [status]="a.latestQuota?.rateLimitStatus || 'Unknown'"></fc-status-badge>
                          @if (a.cooldownUntilUtc) {
                            <span class="ml-2 text-[11px] font-mono text-zinc-500">until {{ a.cooldownUntilUtc | date:'shortTime' }}</span>
                          }
                        </td>
                      </tr>
                    } @empty {
                      <tr><td colspan="5" class="px-4 py-6 text-center text-zinc-500">No linked account quota records for this worker yet.</td></tr>
                    }
                  </tbody>
                </table>
              </div>
            }
          </div>
        }

        <!-- TAB: WORKSPACE FILES -->
        @if (activeTab() === 'files') {
          <div class="grid grid-cols-1 lg:grid-cols-12 gap-4 text-xs">
            <div class="lg:col-span-6 border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60">
              <div class="px-3.5 py-2.5 border-b border-zinc-200 dark:border-zinc-800 flex items-center justify-between gap-2 bg-zinc-50 dark:bg-zinc-900">
                <div class="flex items-center gap-1.5 font-mono text-[11px] truncate">
                  <button type="button" (click)="browseFiles('/')" class="hover:underline">/workspace</button>
                  @if (currentFilePath() !== '/') {
                    <span class="text-zinc-400">{{ currentFilePath() }}</span>
                  }
                </div>
                <div class="flex items-center gap-1.5 shrink-0">
                  @if (currentFilePath() !== '/') {
                    <button type="button" (click)="navigateUp()" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">↑ Up</button>
                  }
                  <button type="button" (click)="createFolder()" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">+ Folder</button>
                  <button type="button" (click)="browseFiles(currentFilePath())" class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-700">Refresh</button>
                </div>
              </div>
              <div class="divide-y divide-zinc-200 dark:divide-zinc-800 max-h-[480px] overflow-y-auto">
                @for (entry of workspaceEntries(); track entry.name) {
                  <div class="px-3.5 py-2 flex items-center justify-between hover:bg-zinc-50 dark:hover:bg-zinc-900/80 cursor-pointer"
                       (click)="openEntry(entry)">
                    <div class="flex items-center gap-2 font-mono text-[11px] truncate">
                      <span class="text-zinc-400">{{ entry.type === 'dir' ? '[dir]' : '[file]' }}</span>
                      <span class="truncate">{{ entry.name }}</span>
                    </div>
                    <div class="flex items-center gap-2 text-[11px] text-zinc-400 font-mono shrink-0" (click)="$event.stopPropagation()">
                      <span>{{ entry.type === 'dir' ? '-' : (entry.sizeBytes + ' B') }}</span>
                      @if (entry.type !== 'dir') {
                        <a [href]="downloadUrl(entry)" class="underline text-zinc-600 dark:text-zinc-300">DL</a>
                      }
                      <button type="button" (click)="deleteEntry(entry)" class="text-rose-500 hover:underline">Del</button>
                    </div>
                  </div>
                } @empty {
                  <div class="px-4 py-8 text-center text-zinc-500">Directory empty or worker volume unavailable.</div>
                }
              </div>
            </div>

            <div class="lg:col-span-6 border border-zinc-200 dark:border-zinc-800 rounded-lg overflow-hidden bg-white dark:bg-zinc-900/60 flex flex-col">
              <div class="px-3.5 py-2.5 border-b border-zinc-200 dark:border-zinc-800 flex items-center justify-between bg-zinc-50 dark:bg-zinc-900 font-mono text-[11px]">
                <span>{{ filePreview()?.name || 'Select a file to preview' }}</span>
                @if (filePreview(); as fp) {
                  <span class="text-zinc-500">{{ fp.sizeBytes }} B @if (fp.truncated) { · truncated }</span>
                }
              </div>
              @if (filePreview(); as fp) {
                @if (fp.isText) {
                  <pre class="p-3.5 font-mono text-[11px] bg-zinc-950 text-zinc-200 flex-1 max-h-[480px] overflow-auto whitespace-pre-wrap">{{ fp.content }}</pre>
                } @else {
                  <div class="p-8 text-center text-zinc-500">Binary file cannot be previewed inline. Use Download link.</div>
                }
              } @else {
                <div class="p-8 text-center text-zinc-500">Click any text file in the directory list to inspect contents.</div>
              }
            </div>
          </div>
        }
      }

      <!-- AI Account Create/Edit Drawer -->
      <fc-detail-drawer [open]="accountDrawerOpen()" [title]="editingAccountId ? 'Edit AI Account' : 'Create AI Account'" subtitle="Linked to Worker" (close)="accountDrawerOpen.set(false)">
        <form (ngSubmit)="saveAccount()" class="space-y-3 text-xs">
          <div>
            <label class="block font-medium mb-1">Display Name</label>
            <input name="dn" [(ngModel)]="accountForm.displayName" required class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
          </div>
          <div class="grid grid-cols-2 gap-3">
            <div>
              <label class="block font-medium mb-1">Provider</label>
              <select name="p" [(ngModel)]="accountForm.provider" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-white dark:bg-zinc-900">
                <option value="agy">agy</option>
                <option value="codex">codex</option>
              </select>
            </div>
            <div>
              <label class="block font-medium mb-1">Subscription Type</label>
              <input name="sub" [(ngModel)]="accountForm.subscriptionType" placeholder="plus / pro / team" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
            </div>
          </div>
          <div class="grid grid-cols-2 gap-3">
            <div>
              <label class="block font-medium mb-1">Default Model</label>
              <input name="dm" [(ngModel)]="accountForm.defaultModel" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent font-mono" />
            </div>
            <div>
              <label class="block font-medium mb-1">Max Concurrency</label>
              <input name="mc" type="number" min="1" max="16" [(ngModel)]="accountForm.maxConcurrentExecutions" class="w-full px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700 bg-transparent" />
            </div>
          </div>
          <div class="pt-3 flex justify-end gap-2">
            <button type="button" (click)="accountDrawerOpen.set(false)" class="px-3 py-1.5 rounded border border-zinc-300 dark:border-zinc-700">Cancel</button>
            <button type="submit" class="px-3 py-1.5 rounded bg-zinc-900 text-white dark:bg-zinc-100 dark:text-zinc-900 font-medium">Save Account</button>
          </div>
        </form>
      </fc-detail-drawer>
    </div>
  `
})
export class WorkerInstanceDetailComponent implements OnInit, OnDestroy {
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly api = inject(ApiService);
  private readonly realtime = inject(RealtimeService);

  private routeSub?: Subscription;
  private rtSub?: Subscription;
  private term?: Terminal;
  private fitAddon?: FitAddon;
  private ws?: WebSocket;
  private resizeListener?: () => void;

  @ViewChild('terminalHost') terminalHost?: ElementRef<HTMLDivElement>;

  readonly workerId = signal('');
  readonly activeTab = signal<DetailTab>('overview');
  readonly loading = signal(true);
  readonly feedback = signal('');

  readonly worker = signal<any>(null);
  readonly poolEntry = signal<PoolWorkerView | null>(null);
  readonly connection = signal<any>(null);
  readonly operations = signal<any[]>([]);
  readonly exportedJson = signal('');

  readonly logsStdout = signal('');
  readonly logsStderr = signal('');
  readonly logFilter = signal('');
  readonly logStream = signal<'all' | 'stdout' | 'stderr'>('all');

  readonly env = signal<any>(null);
  readonly catalog = signal<any[]>([]);

  readonly allAccounts = signal<AiAccountDto[]>([]);
  readonly quotaData = signal<any>(null);
  readonly showAllQuotaAccounts = signal(false);
  readonly accountDrawerOpen = signal(false);
  editingAccountId: string | null = null;
  linkAccountId = '';
  accountForm: any = { displayName: '', provider: 'agy', subscriptionType: '', defaultModel: '', maxConcurrentExecutions: 1, isEnabled: true };

  readonly currentFilePath = signal('/');
  readonly workspaceEntries = signal<any[]>([]);
  readonly filePreview = signal<any>(null);
  readonly terminalState = signal<'Disconnected' | 'Connecting' | 'Connected' | 'Error'>('Disconnected');

  readonly tabs: { id: DetailTab; label: string }[] = [
    { id: 'overview', label: 'Overview & Connectivity' },
    { id: 'terminal', label: 'Terminal' },
    { id: 'logs', label: 'Logs' },
    { id: 'accounts', label: 'AI Accounts' },
    { id: 'environment', label: 'Environment & Tools' },
    { id: 'quota', label: 'Usage & Quota' },
    { id: 'files', label: 'Workspace Files' }
  ];

  readonly linkedAccounts = computed(() => {
    const id = this.workerId();
    return this.allAccounts().filter(a => a.linkedWorkers?.some(lw => lw.workerId === id));
  });

  readonly unlinkedAccounts = computed(() => {
    const id = this.workerId();
    return this.allAccounts().filter(a => !a.linkedWorkers?.some(lw => lw.workerId === id));
  });

  readonly filteredQuotaAccounts = computed(() => {
    const q = this.quotaData();
    if (!q?.accounts) return [];
    if (this.showAllQuotaAccounts()) return q.accounts;
    const id = this.workerId();
    return q.accounts.filter((a: any) => a.linkedWorkers?.some((lw: any) => lw.workerId === id));
  });

  readonly filteredLogs = computed(() => {
    const stream = this.logStream();
    const text = stream === 'stdout'
      ? this.logsStdout()
      : stream === 'stderr'
        ? this.logsStderr()
        : [this.logsStdout(), this.logsStderr()].filter(Boolean).join('\n--- stderr ---\n');
    const q = this.logFilter().toLowerCase();
    if (!q) return text;
    return text.split('\n').filter(line => line.toLowerCase().includes(q)).join('\n');
  });

  cpuBarWidth(): number {
    const p = this.worker()?.metrics?.cpuPercent;
    return typeof p === 'number' ? Math.min(100, Math.max(0, p)) : 0;
  }

  memBarWidth(): number {
    const m = this.worker()?.metrics;
    if (!m?.memoryUsageBytes || !m?.memoryLimitBytes) return 0;
    return Math.min(100, Math.round((m.memoryUsageBytes / m.memoryLimitBytes) * 100));
  }

  ngOnInit() {
    this.routeSub = this.route.paramMap.subscribe(params => {
      const id = params.get('id') || '';
      const tab = (this.route.snapshot.queryParamMap.get('tab') as DetailTab) || 'overview';
      this.workerId.set(id);
      this.activeTab.set(this.tabs.some(t => t.id === tab) ? tab : 'overview');
      this.disposeTerminal();
      if (id) this.refreshAll();
    });

    this.rtSub = this.realtime.events$.subscribe(e => {
      if (e.name.startsWith('workers')) this.loadCore();
    });
  }

  ngOnDestroy() {
    this.routeSub?.unsubscribe();
    this.rtSub?.unsubscribe();
    this.disposeTerminal();
  }

  async refreshAll() {
    this.loading.set(true);
    try {
      await this.loadCore();
      await this.loadTabSpecificData(this.activeTab());
    } finally {
      this.loading.set(false);
    }
  }

  async loadCore() {
    const id = this.workerId();
    if (!id) return;
    const [w, pool, conn, ops, accts, q] = await Promise.all([
      this.api.getWorker(id).catch(() => null),
      this.api.listPool().catch(() => [] as PoolWorkerView[]),
      this.api.getWorkerConnection(id).catch(() => null),
      this.api.getWorkerOperations(id).catch(() => []),
      this.api.listAiAccounts().catch(() => [] as AiAccountDto[]),
      this.api.getQuotaOverview().catch(() => null)
    ]);
    this.worker.set(w);
    this.poolEntry.set(pool.find(p => p.worker.workerId === id) || null);
    this.connection.set(conn);
    this.operations.set(ops);
    this.allAccounts.set(accts);
    this.quotaData.set(q);
    if (!this.linkAccountId) {
      const firstUnlinked = accts.find(a => !a.linkedWorkers?.some(lw => lw.workerId === id));
      if (firstUnlinked) this.linkAccountId = firstUnlinked.id;
    }
  }

  selectTab(tab: DetailTab) {
    this.activeTab.set(tab);
    this.router.navigate([], { relativeTo: this.route, queryParams: { tab }, queryParamsHandling: 'merge', replaceUrl: true });
    if (tab !== 'terminal') this.disposeTerminal();
    this.loadTabSpecificData(tab);
  }

  private async loadTabSpecificData(tab: DetailTab) {
    const id = this.workerId();
    if (!id) return;
    if (tab === 'logs') await this.loadLogs();
    else if (tab === 'environment') {
      const [env, cat] = await Promise.all([
        this.api.getWorkerEnvironment(id).catch(() => null),
        this.api.getPackageCatalog().catch(() => [])
      ]);
      this.env.set(env);
      this.catalog.set(cat);
    } else if (tab === 'files') {
      await this.browseFiles(this.currentFilePath());
    } else if (tab === 'terminal') {
      setTimeout(() => this.connectTerminal(), 60);
    }
  }

  async startWorker() {
    await this.api.startWorker(this.workerId());
    this.feedback.set('Start requested.');
    await this.loadCore();
  }

  async renameWorker() {
    const w = this.worker();
    if (!w) return;
    const nextName = prompt('Enter new worker display name:', w.displayName)?.trim();
    if (!nextName || nextName === w.displayName) return;
    try {
      await this.api.patchWorker(w.id, { displayName: nextName });
      this.feedback.set(`Renamed worker to '${nextName}'.`);
      await this.loadCore();
    } catch (e: any) {
      this.feedback.set(e?.error?.error || 'Failed to rename worker.');
    }
  }

  async stopWorker() {
    await this.api.stopWorker(this.workerId());
    this.feedback.set('Stop requested.');
    await this.loadCore();
  }

  async restartWorker() {
    await this.api.restartWorker(this.workerId());
    this.feedback.set('Restart requested.');
    await this.loadCore();
  }

  async probeAuth() {
    try {
      const res = await this.api.probeWorkerAuth(this.workerId());
      this.feedback.set(`AI Auth Probe: ${res.state}${res.accountLabel ? ' (' + res.accountLabel + ')' : ''} — ${res.detail || ''}`);
      await this.loadCore();
    } catch (e: any) {
      this.feedback.set(e?.error?.error || 'Auth probe failed.');
    }
  }

  async registerToPool() {
    await this.api.registerManagedToPool(this.workerId());
    this.feedback.set('Registered worker in Control Center pool.');
    await this.loadCore();
  }

  async togglePoolPause() {
    const pe = this.poolEntry();
    if (!pe) return;
    await this.api.configurePoolWorker(this.workerId(), { isPaused: !pe.worker.isPaused });
    await this.loadCore();
  }

  async deleteWorker() {
    const w = this.worker();
    if (!w || !confirm(`Delete worker '${w.displayName}'? Persistent auth volumes stay preserved unless separately pruned.`)) return;
    await this.api.deleteWorker(w.id, false);
    this.router.navigate(['/workers/instances']);
  }

  async testConnectivity() {
    const res = await this.api.testWorkerConnectivity(this.workerId());
    this.feedback.set(`SSH Connectivity: ${res.summary}`);
    await this.loadCore();
  }

  async rotateSshKey() {
    const res = await this.api.rotateWorkerSshKey(this.workerId());
    this.feedback.set('Rotated managed SSH keypair.');
    this.exportedJson.set(JSON.stringify(res, null, 2));
    await this.loadCore();
  }

  async exportConfig(bundle: boolean) {
    const data = bundle ? await this.api.exportWorkerBundle(this.workerId()) : await this.api.exportWorkerConfig(this.workerId());
    this.exportedJson.set(JSON.stringify(data, null, 2));
  }

  async loadLogs() {
    const res = await this.api.getWorkerLogs(this.workerId()).catch(() => ({ stdout: '', stderr: '' }));
    this.logsStdout.set(res.stdout || '');
    this.logsStderr.set(res.stderr || '');
  }

  copyLogs() {
    navigator.clipboard?.writeText(this.filteredLogs());
    this.feedback.set('Copied logs to clipboard.');
  }

  envEntries(map?: Record<string, string>) {
    if (!map) return [];
    return Object.entries(map).map(([key, value]) => ({ key, value }));
  }

  async installPackage(pkgId: string) {
    await this.api.installPackages(this.workerId(), [pkgId]);
    this.feedback.set(`Queued installation of '${pkgId}' on ${this.worker()?.displayName}.`);
    await this.loadTabSpecificData('environment');
  }

  openNewAccount() {
    this.editingAccountId = null;
    this.accountForm = {
      displayName: `${this.worker()?.displayName || 'worker'}-${this.worker()?.provider || 'agy'}`,
      provider: this.worker()?.provider || 'agy',
      subscriptionType: '',
      defaultModel: '',
      maxConcurrentExecutions: 1,
      isEnabled: true
    };
    this.accountDrawerOpen.set(true);
  }

  editAccount(a: AiAccountDto) {
    this.editingAccountId = a.id;
    this.accountForm = {
      displayName: a.displayName,
      provider: a.provider,
      subscriptionType: a.subscriptionType || '',
      defaultModel: a.defaultModel || '',
      maxConcurrentExecutions: a.maxConcurrentExecutions,
      isEnabled: a.isEnabled
    };
    this.accountDrawerOpen.set(true);
  }

  async saveAccount() {
    if (this.editingAccountId) {
      await this.api.updateAiAccount(this.editingAccountId, this.accountForm);
      this.feedback.set('Updated AI account.');
    } else {
      const created = await this.api.createAiAccount(this.accountForm);
      await this.api.linkAccountWorker(created.id, this.workerId(), true);
      this.feedback.set(`Created & linked AI account '${created.displayName}' to this worker.`);
    }
    this.accountDrawerOpen.set(false);
    await this.loadCore();
  }

  async linkExistingAccount() {
    if (!this.linkAccountId) return;
    await this.api.linkAccountWorker(this.linkAccountId, this.workerId(), true);
    this.feedback.set('Linked AI account to worker.');
    this.linkAccountId = '';
    await this.loadCore();
  }

  async unlinkAccount(a: AiAccountDto) {
    await this.api.unlinkAccountWorker(a.id, this.workerId());
    this.feedback.set(`Unlinked '${a.displayName}' from this worker.`);
    await this.loadCore();
  }

  async verifyAccount(a: AiAccountDto) {
    try {
      await this.api.verifyAiAccount(a.id, this.workerId());
      this.feedback.set(`Verified '${a.displayName}' via ${this.worker()?.displayName}.`);
      await this.loadCore();
    } catch (e: any) {
      this.feedback.set(e?.error?.error || 'Verification failed.');
    }
  }

  async clearCooldown(a: AiAccountDto) {
    await this.api.clearAccountCooldown(a.id);
    this.feedback.set(`Cleared cooldown on '${a.displayName}'.`);
    await this.loadCore();
  }

  async browseFiles(path: string) {
    const clean = path || '/';
    this.currentFilePath.set(clean);
    const entries = await this.api.listWorkerWorkspace(this.workerId(), clean).catch(() => []);
    entries.sort((a, b) => (a.type === b.type ? a.name.localeCompare(b.name) : a.type === 'dir' ? -1 : 1));
    this.workspaceEntries.set(entries);
  }

  navigateUp() {
    const parts = this.currentFilePath().split('/').filter(Boolean);
    parts.pop();
    this.browseFiles('/' + parts.join('/'));
  }

  private entryPath(entry: any): string {
    const base = this.currentFilePath() === '/' ? '' : this.currentFilePath();
    return `${base}/${entry.name}`;
  }

  async openEntry(entry: any) {
    const target = this.entryPath(entry);
    if (entry.type === 'dir') {
      this.filePreview.set(null);
      await this.browseFiles(target);
    } else {
      const preview = await this.api.previewWorkerWorkspaceFile(this.workerId(), target).catch(() => null);
      this.filePreview.set(preview);
    }
  }

  downloadUrl(entry: any): string {
    return this.api.getWorkerWorkspaceDownloadUrl(this.workerId(), this.entryPath(entry));
  }

  async createFolder() {
    const name = prompt('New folder name inside ' + this.currentFilePath());
    if (!name?.trim()) return;
    const base = this.currentFilePath() === '/' ? '' : this.currentFilePath();
    await this.api.mkdirWorkerWorkspace(this.workerId(), `${base}/${name.trim()}`);
    await this.browseFiles(this.currentFilePath());
  }

  async deleteEntry(entry: any) {
    if (!confirm(`Delete '${entry.name}' from worker workspace?`)) return;
    await this.api.deleteWorkerWorkspace(this.workerId(), this.entryPath(entry));
    if (this.filePreview()?.name === entry.name) this.filePreview.set(null);
    await this.browseFiles(this.currentFilePath());
  }

  connectTerminal() {
    const host = this.terminalHost?.nativeElement;
    if (!host || this.worker()?.runtimeState !== 'Running') return;
    this.disposeTerminal();
    this.terminalState.set('Connecting');

    const term = new Terminal({
      fontSize: 12,
      fontFamily: 'ui-monospace, SFMono-Regular, Menlo, monospace',
      theme: { background: '#09090b', foreground: '#e4e4e7' }
    });
    const fitAddon = new FitAddon();
    term.loadAddon(fitAddon);
    term.open(host);
    fitAddon.fit();

    const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
    const ws = new WebSocket(`${proto}//${location.host}/api/v1/workers/${this.workerId()}/terminal/ws`);
    ws.binaryType = 'arraybuffer';

    ws.onopen = () => {
      this.terminalState.set('Connected');
      fitAddon.fit();
      ws.send(JSON.stringify({ type: 'resize', cols: term.cols, rows: term.rows }));
    };
    ws.onmessage = (ev) => {
      if (typeof ev.data === 'string') term.write(ev.data);
      else term.write(new Uint8Array(ev.data));
    };
    ws.onclose = () => {
      this.terminalState.set('Disconnected');
      term.writeln('\r\n[terminal session closed]');
    };
    ws.onerror = () => this.terminalState.set('Error');

    term.onData(d => { if (ws.readyState === WebSocket.OPEN) ws.send(d); });
    this.resizeListener = () => {
      fitAddon.fit();
      if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify({ type: 'resize', cols: term.cols, rows: term.rows }));
    };
    window.addEventListener('resize', this.resizeListener);

    this.term = term;
    this.fitAddon = fitAddon;
    this.ws = ws;
  }

  clearTerminal() { this.term?.clear(); }

  private disposeTerminal() {
    if (this.resizeListener) {
      window.removeEventListener('resize', this.resizeListener);
      this.resizeListener = undefined;
    }
    this.ws?.close();
    this.term?.dispose();
    this.ws = undefined;
    this.term = undefined;
    this.fitAddon = undefined;
    this.terminalState.set('Disconnected');
  }
}
