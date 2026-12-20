import '@angular/compiler';
import { describe, it, expect, vi } from 'vitest';

vi.mock('@xterm/xterm', () => ({ Terminal: class {} }));
vi.mock('@xterm/addon-fit', () => ({ FitAddon: class {} }));

import { WORKSPACES } from './navigation';
import { routes } from '../app.routes';

describe('Factory Central V2.1 Simplified Navigation', () => {
  it('defines the workspace sections with clear names and icons', () => {
    expect(WORKSPACES.map(w => w.id)).toEqual([
      'dashboard',
      'workers',
      'control-center',
      'requirements',
      'deployments',
      'settings'
    ]);
    expect(WORKSPACES.find(w => w.id === 'dashboard')?.items.map(i => i.route)).toEqual(['/dashboard']);
    expect(WORKSPACES.find(w => w.id === 'workers')?.items.map(i => i.route)).toEqual(['/workers/instances', '/workers/templates']);
    expect(WORKSPACES.find(w => w.id === 'control-center')?.items.map(i => i.route)).toEqual([
      '/control-center/projects',
      '/control-center/pool',
      '/control-center/queue',
      '/control-center/executions'
    ]);
    expect(WORKSPACES.find(w => w.id === 'requirements')?.items.map(i => i.route)).toEqual([
      '/requirements',
      '/requirements/history',
      '/requirements/design-artifacts'
    ]);
    expect(WORKSPACES.find(w => w.id === 'settings')?.items.map(i => i.route)).toEqual([
      '/settings/general',
      '/settings/integrations',
      '/settings/logs'
    ]);
    expect(WORKSPACES.find(w => w.id === 'deployments')?.items.map(i => i.route)).toEqual(['/deployments']);
  });

  it('registers routes for every navigation item and detail view while excluding out-of-scope tools', () => {
    const definedPaths = new Set(routes.map(r => '/' + r.path));
    for (const ws of WORKSPACES) {
      for (const item of ws.items) {
        expect(definedPaths.has(item.route)).toBe(true);
      }
    }
    expect(definedPaths.has('/workers/instances/:id')).toBe(true);
    expect(definedPaths.has('/control-center/projects/:id')).toBe(true);

    const excluded = ['jira-board', 'planning', 'knowledge-editor', 'pr-management', 'chatbot', 'approval'];
    for (const route of definedPaths) {
      for (const term of excluded) {
        expect(route.includes(term)).toBe(false);
      }
    }
  });
});
