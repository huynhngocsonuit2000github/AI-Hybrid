import '@angular/compiler';
import { describe, it, expect, vi } from 'vitest';

vi.mock('@xterm/xterm', () => ({ Terminal: class {} }));
vi.mock('@xterm/addon-fit', () => ({ FitAddon: class {} }));

import { WORKSPACES } from './navigation';
import { routes } from '../app.routes';

describe('Factory Central Navigation & Boundaries', () => {
  it('defines exactly 5 independent workspaces', () => {
    expect(WORKSPACES.map(w => w.id)).toEqual([
      'overview',
      'workers',
      'control-center',
      'requirements',
      'settings'
    ]);
  });

  it('registers routes for every contextual sidebar item and excludes out-of-scope tools', () => {
    const definedPaths = new Set(routes.map(r => '/' + r.path));
    for (const ws of WORKSPACES) {
      for (const item of ws.items) {
        expect(definedPaths.has(item.route)).toBe(true);
      }
    }
    expect(definedPaths.has('/workers/instances/:id')).toBe(true);
    expect(definedPaths.has('/control-center/projects/:id')).toBe(true);
    const workersSidebar = WORKSPACES.find(w => w.id === 'workers')?.items.map(i => i.route) ?? [];
    expect(workersSidebar).toEqual(['/workers/overview', '/workers/templates', '/workers/instances']);
    const excluded = ['jira-board', 'planning', 'knowledge-editor', 'pr-management', 'chatbot', 'approval'];
    for (const route of definedPaths) {
      for (const term of excluded) {
        expect(route.includes(term)).toBe(false);
      }
    }
  });
});
