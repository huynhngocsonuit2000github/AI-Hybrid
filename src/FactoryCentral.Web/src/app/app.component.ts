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
      <div class="min-h-screen flex items-center justify-center text-sm text-zinc-500">Connecting to Factory Central...</div>
    } @else if (!session()?.authenticated) {
      <fc-auth-gate
        [setupRequired]="Boolean(session()?.setupRequired)"
        [busy]="authBusy()"
        [error]="authError()"
        (submit)="handleAuth($event)">
      </fc-auth-gate>
    } @else {
      <div class="h-screen flex flex-col bg-zinc-50 dark:bg-zinc-950 text-zinc-900 dark:text-zinc-100 overflow-hidden">
        <!-- Top Bar -->
        <header class="h-13 px-4 border-b border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-950 flex items-center justify-between shrink-0">
          <div class="flex items-center gap-3">
            <button type="button" (click)="sidebarCollapsed.set(!sidebarCollapsed())"
                    aria-label="Toggle navigation sidebar"
                    class="p-1.5 rounded-md border border-zinc-200 dark:border-zinc-800 text-zinc-600 dark:text-zinc-300 hover:bg-zinc-100 dark:hover:bg-zinc-900">
              <svg class="w-4 h-4" fill="none" stroke="currentColor" stroke-width="1.8" viewBox="0 0 24 24">
                <path stroke-linecap="round" stroke-linejoin="round" d="M3.75 6.75h16.5M3.75 12h16.5m-16.5 5.25h16.5" />
              </svg>
            </button>
            <a routerLink="/dashboard" class="flex items-center gap-2">
              <span class="font-semibold text-sm tracking-tight">Factory Central</span>
              <span class="px-1.5 py-0.5 text-[11px] font-mono rounded bg-zinc-100 dark:bg-zinc-900 border border-zinc-200 dark:border-zinc-800 text-zinc-500">V2.1</span>
            </a>
            <span class="text-zinc-300 dark:text-zinc-700">/</span>
            <span class="text-sm font-medium text-zinc-700 dark:text-zinc-200">{{ activeWorkspace().label }}</span>
          </div>

          <div class="flex items-center gap-2.5 text-xs">
            <span class="inline-flex items-center gap-1.5 px-2.5 py-1 rounded-md border border-zinc-200 dark:border-zinc-800 font-mono">
              <span class="w-2 h-2 rounded-full" [class]="realtime.connected() ? 'bg-emerald-500' : 'bg-amber-500'"></span>
              {{ realtime.connected() ? 'LIVE' : 'POLL' }}
            </span>
            <button type="button" (click)="theme.toggle()"
                    class="px-3 py-1.5 rounded-md border border-zinc-200 dark:border-zinc-800 hover:bg-zinc-100 dark:hover:bg-zinc-900">
              {{ theme.dark() ? 'Light' : 'Dark' }}
            </button>
            <span class="font-mono text-zinc-500 px-1">{{ session()?.username }}</span>
            <button type="button" (click)="logout()"
                    class="px-3 py-1.5 rounded-md border border-zinc-200 dark:border-zinc-800 hover:bg-zinc-100 dark:hover:bg-zinc-900">
              Sign out
            </button>
          </div>
        </header>

        <div class="flex-1 flex min-h-0">
          <!-- Unified Navigation Sidebar with Icons & Clear Labels -->
          @if (!sidebarCollapsed()) {
            <aside aria-label="Workspace navigation"
                   class="w-60 border-r border-zinc-200 dark:border-zinc-800 bg-white dark:bg-zinc-950 overflow-y-auto py-4 px-3 space-y-5 shrink-0">
              @for (ws of workspaces; track ws.id) {
                <div class="space-y-1">
                  <div class="px-2.5 py-1 flex items-center gap-2 text-xs font-semibold uppercase tracking-wider text-zinc-500 dark:text-zinc-400">
                    @switch (ws.icon) {
                      @case ('dashboard') {
                        <svg class="w-4 h-4 shrink-0" fill="none" stroke="currentColor" stroke-width="1.8" viewBox="0 0 24 24">
                          <path stroke-linecap="round" stroke-linejoin="round" d="M3 13.125C3 12.504 3.504 12 4.125 12h2.25c.621 0 1.125.504 1.125 1.125v6.75C7.5 20.496 6.996 21 6.375 21h-2.25A1.125 1.125 0 0 1 3 19.875v-6.75ZM9.75 8.625c0-.621.504-1.125 1.125-1.125h2.25c.621 0 1.125.504 1.125 1.125v11.25c0 .621-.504 1.125-1.125 1.125h-2.25a1.125 1.125 0 0 1-1.125-1.125V8.625ZM16.5 4.125c0-.621.504-1.125 1.125-1.125h2.25C20.496 3 21 3.504 21 4.125v15.75c0 .621-.504 1.125-1.125 1.125h-2.25a1.125 1.125 0 0 1-1.125-1.125V4.125Z" />
                        </svg>
                      }
                      @case ('workers') {
                        <svg class="w-4 h-4 shrink-0" fill="none" stroke="currentColor" stroke-width="1.8" viewBox="0 0 24 24">
                          <path stroke-linecap="round" stroke-linejoin="round" d="M5.25 14.25h13.5m-13.5 0a3 3 0 0 1-3-3m3 3a3 3 0 1 0 0 6h13.5a3 3 0 1 0 0-6m-16.5-3a3 3 0 0 1 3-3h13.5a3 3 0 0 1 3 3m-19.5 0a4.5 4.5 0 0 1 .9-2.7L5.737 5.1a3.375 3.375 0 0 1 2.7-1.35h7.126c1.062 0 2.062.5 2.7 1.35l2.587 3.45a4.5 4.5 0 0 1 .9 2.7" />
                        </svg>
                      }
                      @case ('control-center') {
                        <svg class="w-4 h-4 shrink-0" fill="none" stroke="currentColor" stroke-width="1.8" viewBox="0 0 24 24">
                          <path stroke-linecap="round" stroke-linejoin="round" d="M3.75 6A2.25 2.25 0 0 1 6 3.75h2.25A2.25 2.25 0 0 1 10.5 6v2.25a2.25 2.25 0 0 1-2.25 2.25H6a2.25 2.25 0 0 1-2.25-2.25V6ZM3.75 15.75A2.25 2.25 0 0 1 6 13.5h2.25a2.25 2.25 0 0 1 2.25 2.25V18a2.25 2.25 0 0 1-2.25 2.25H6A2.25 2.25 0 0 1 3.75 18v-2.25ZM13.5 6a2.25 2.25 0 0 1 2.25-2.25H18A2.25 2.25 0 0 1 20.25 6v2.25A2.25 2.25 0 0 1 18 10.5h-2.25a2.25 2.25 0 0 1-2.25-2.25V6ZM13.5 15.75a2.25 2.25 0 0 1 2.25-2.25H18a2.25 2.25 0 0 1 2.25 2.25V18A2.25 2.25 0 0 1 18 20.25h-2.25A2.25 2.25 0 0 1 13.5 18v-2.25Z" />
                        </svg>
                      }
                      @case ('requirements') {
                        <svg class="w-4 h-4 shrink-0" fill="none" stroke="currentColor" stroke-width="1.8" viewBox="0 0 24 24">
                          <path stroke-linecap="round" stroke-linejoin="round" d="M7.5 21 3 16.5m0 0L7.5 12M3 16.5h13.5m0-13.5L21 7.5m0 0L16.5 12M21 7.5H7.5" />
                        </svg>
                      }
                      @case ('deployments') {
                        <svg class="w-4 h-4 shrink-0" fill="none" stroke="currentColor" stroke-width="1.8" viewBox="0 0 24 24">
                          <path stroke-linecap="round" stroke-linejoin="round" d="m12 3 8 4.5v9L12 21l-8-4.5v-9L12 3Zm0 18v-9m-8-4.5 8 4.5 8-4.5"/>
                        </svg>
                      }
                      @case ('settings') {
                        <svg class="w-4 h-4 shrink-0" fill="none" stroke="currentColor" stroke-width="1.8" viewBox="0 0 24 24">
                          <path stroke-linecap="round" stroke-linejoin="round" d="M9.594 3.94c.09-.542.56-.94 1.11-.94h2.593c.55 0 1.02.398 1.11.94l.213 1.281c.063.374.313.686.645.87.074.04.147.083.22.127.325.196.72.257 1.075.124l1.217-.456a1.125 1.125 0 0 1 1.37.49l1.296 2.247a1.125 1.125 0 0 1-.26 1.431l-1.003.827c-.293.241-.438.613-.43.992a7.723 7.723 0 0 1 0 .255c-.008.378.137.75.43.991l1.004.827c.424.35.534.955.26 1.43l-1.298 2.247a1.125 1.125 0 0 1-1.369.491l-1.217-.456c-.355-.133-.75-.072-1.076.124a6.47 6.47 0 0 1-.22.128c-.331.183-.581.495-.644.869l-.213 1.281c-.09.543-.56.94-1.11.94h-2.594c-.55 0-1.019-.398-1.11-.94l-.213-1.281c-.062-.374-.312-.686-.644-.87a6.52 6.52 0 0 1-.22-.127c-.325-.196-.72-.257-1.076-.124l-1.217.456a1.125 1.125 0 0 1-1.369-.49l-1.297-2.247a1.125 1.125 0 0 1 .26-1.431l1.004-.827c.292-.24.437-.613.43-.991a6.932 6.932 0 0 1 0-.255c.007-.38-.138-.751-.43-.992l-1.004-.827a1.125 1.125 0 0 1-.26-1.43l1.297-2.247a1.125 1.125 0 0 1 1.37-.491l1.216.456c.356.133.751.072 1.076-.124.072-.044.146-.086.22-.128.332-.183.582-.495.644-.869l.214-1.28Z" />
                          <path stroke-linecap="round" stroke-linejoin="round" d="M15 12a3 3 0 1 1-6 0 3 3 0 0 1 6 0Z" />
                        </svg>
                      }
                    }
                    <span>{{ ws.label }}</span>
                  </div>
                  <div class="space-y-0.5">
                    @for (item of ws.items; track item.route) {
                      <a [routerLink]="item.route"
                         [routerLinkActiveOptions]="{ exact: item.route === '/requirements' || item.route === '/dashboard' }"
                         routerLinkActive="bg-zinc-100 dark:bg-zinc-900 text-zinc-900 dark:text-zinc-100 font-medium border-zinc-200 dark:border-zinc-800"
                         class="block px-3 py-2 rounded-md text-sm border border-transparent text-zinc-600 dark:text-zinc-400 hover:bg-zinc-100/70 dark:hover:bg-zinc-900/70 hover:text-zinc-900 dark:hover:text-zinc-100 transition-colors">
                        {{ item.label }}
                      </a>
                    }
                  </div>
                </div>
              }
            </aside>
          }

          <!-- Main Content -->
          <main class="flex-1 overflow-y-auto p-6 lg:p-8">
            <div class="max-w-[1400px] mx-auto">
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
    const workspace = this.currentUrl().split(/[/?#]/)[1];
    return WORKSPACES.find(entry => entry.id === workspace) ?? WORKSPACES[0];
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
