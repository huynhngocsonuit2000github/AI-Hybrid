import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { Router, RouterLink, RouterLinkActive, RouterOutlet, NavigationEnd } from '@angular/router';
import { filter } from 'rxjs';
import { ApiService } from './core/api.service';
import { RealtimeService } from './core/realtime.service';
import { ThemeService } from './core/theme.service';
import { WORKSPACES, WorkspaceDefinition } from './core/navigation';
import { SessionState } from './core/models';
import { AuthGateComponent } from './shared/auth-gate.component';

@Component({
  selector: 'fc-root',
  standalone: true,
  imports: [RouterOutlet, RouterLink, RouterLinkActive, AuthGateComponent],
  template: `
    @if (checkingSession()) {
      <div class="min-h-screen flex items-center justify-center text-xs text-zinc-500">Connecting to Factory Central...</div>
    } @else if (!session()?.authenticated) {
      <fc-auth-gate
        [setupRequired]="Boolean(session()?.setupRequired)"
        [busy]="authBusy()"
        [error]="authError()"
        (submit)="handleAuth($event)">
      </fc-auth-gate>
    } @else {
      <div class="h-screen flex flex-col bg-zinc-50 dark:bg-zinc-950 text-zinc-900 dark:text-zinc-100 overflow-hidden">
        <!-- Top Header -->
        <header class="h-11 px-3 border-b border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-950 flex items-center justify-between shrink-0">
          <div class="flex items-center gap-3">
            <button type="button" (click)="sidebarCollapsed.set(!sidebarCollapsed())"
                    aria-label="Toggle navigation sidebar"
                    class="px-2 py-1 rounded border border-zinc-200 dark:border-zinc-800 text-[11px] hover:bg-zinc-100 dark:hover:bg-zinc-900">
              {{ sidebarCollapsed() ? '→' : '←' }}
            </button>
            <div class="flex items-center gap-2">
              <span class="font-semibold text-xs tracking-tight">Factory Central</span>
              <span class="px-1.5 py-0.5 text-[10px] font-mono rounded bg-zinc-100 dark:bg-zinc-900 border border-zinc-200 dark:border-zinc-800 text-zinc-500">V2.0</span>
            </div>
            <span class="text-zinc-300 dark:text-zinc-700">/</span>
            <span class="text-xs font-medium text-zinc-600 dark:text-zinc-300">{{ activeWorkspace().label }}</span>
          </div>

          <div class="flex items-center gap-2 text-xs">
            <span class="inline-flex items-center gap-1.5 px-2 py-0.5 rounded border border-zinc-200 dark:border-zinc-800 text-[11px] font-mono">
              <span class="w-1.5 h-1.5 rounded-full" [class]="realtime.connected() ? 'bg-emerald-500' : 'bg-amber-500'"></span>
              {{ realtime.connected() ? 'LIVE' : 'POLL' }}
            </span>
            <button type="button" (click)="theme.toggle()"
                    class="px-2.5 py-1 rounded border border-zinc-200 dark:border-zinc-800 text-[11px] hover:bg-zinc-100 dark:hover:bg-zinc-900">
              {{ theme.dark() ? 'Light' : 'Dark' }}
            </button>
            <span class="text-[11px] font-mono text-zinc-500 px-1">{{ session()?.username }}</span>
            <button type="button" (click)="logout()"
                    class="px-2.5 py-1 rounded border border-zinc-200 dark:border-zinc-800 text-[11px] hover:bg-zinc-100 dark:hover:bg-zinc-900">
              Sign out
            </button>
          </div>
        </header>

        <div class="flex-1 flex min-h-0">
          <!-- Primary Workspace Rail -->
          <nav aria-label="Primary workspaces"
               class="w-14 border-r border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-950 flex flex-col items-center py-2.5 gap-1.5 shrink-0">
            @for (ws of workspaces; track ws.id) {
              <a [routerLink]="ws.defaultRoute"
                 [title]="ws.label"
                 class="w-10 h-10 rounded-md flex flex-col items-center justify-center text-[10px] font-mono border transition-colors"
                 [class]="activeWorkspace().id === ws.id
                   ? 'bg-zinc-900 text-white border-zinc-900 dark:bg-zinc-100 dark:text-zinc-900 dark:border-zinc-100 font-semibold'
                   : 'border-transparent text-zinc-500 hover:bg-zinc-100 dark:hover:bg-zinc-900 hover:text-zinc-900 dark:hover:text-zinc-100'">
                {{ ws.shortCode }}
              </a>
            }
          </nav>

          <!-- Contextual Workspace Sidebar -->
          @if (!sidebarCollapsed()) {
            <aside aria-label="Workspace navigation"
                   class="w-52 border-r border-zinc-200 dark:border-zinc-800 bg-zinc-50/70 dark:bg-zinc-950 flex flex-col py-3 px-2.5 shrink-0">
              <div class="px-2 pb-2 text-[11px] font-semibold uppercase tracking-wider text-zinc-500">
                {{ activeWorkspace().label }}
              </div>
              <div class="space-y-0.5">
                @for (item of activeWorkspace().items; track item.route) {
                  <a [routerLink]="item.route"
                     routerLinkActive="bg-zinc-200/80 dark:bg-zinc-800 text-zinc-900 dark:text-zinc-100 font-medium"
                     class="block px-2.5 py-1.5 rounded text-xs text-zinc-600 dark:text-zinc-400 hover:bg-zinc-200/50 dark:hover:bg-zinc-900 hover:text-zinc-900 dark:hover:text-zinc-100">
                    {{ item.label }}
                  </a>
                }
              </div>
            </aside>
          }

          <!-- Main Content -->
          <main class="flex-1 overflow-y-auto p-6">
            <div class="max-w-7xl mx-auto">
              <router-outlet></router-outlet>
            </div>
          </main>
        </div>
      </div>
    }
  `
})
export class AppComponent implements OnInit {
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);
  readonly realtime = inject(RealtimeService);
  readonly theme = inject(ThemeService);

  readonly workspaces = WORKSPACES;
  readonly session = signal<SessionState | null>(null);
  readonly checkingSession = signal(true);
  readonly authBusy = signal(false);
  readonly authError = signal('');
  readonly sidebarCollapsed = signal(false);
  readonly currentUrl = signal(location.pathname);

  readonly activeWorkspace = computed<WorkspaceDefinition>(() => {
    const url = this.currentUrl();
    if (url.startsWith('/workers')) return WORKSPACES[1];
    if (url.startsWith('/control-center')) return WORKSPACES[2];
    if (url.startsWith('/requirements')) return WORKSPACES[3];
    if (url.startsWith('/settings')) return WORKSPACES[4];
    return WORKSPACES[0];
  });

  protected readonly Boolean = Boolean;

  async ngOnInit() {
    this.router.events.pipe(filter((e): e is NavigationEnd => e instanceof NavigationEnd))
      .subscribe(e => this.currentUrl.set(e.urlAfterRedirects));
    await this.refreshSession();
  }

  async refreshSession() {
    this.checkingSession.set(true);
    try {
      const s = await this.api.getSession();
      this.session.set(s);
      if (s.authenticated) this.realtime.start();
      else this.realtime.stop();
    } catch {
      this.session.set({ authenticated: false, setupRequired: false });
    } finally {
      this.checkingSession.set(false);
    }
  }

  async handleAuth(ev: { username: string; password: string; setup: boolean }) {
    this.authBusy.set(true);
    this.authError.set('');
    try {
      if (ev.setup) await this.api.setupAdmin(ev.username, ev.password);
      else await this.api.login(ev.username, ev.password);
      await this.refreshSession();
    } catch (err: any) {
      this.authError.set(err?.error?.error || 'Authentication failed. Check credentials.');
    } finally {
      this.authBusy.set(false);
    }
  }

  async logout() {
    await this.api.logout();
    this.realtime.stop();
    await this.refreshSession();
  }
}
