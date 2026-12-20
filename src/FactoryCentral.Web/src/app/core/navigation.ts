export interface SidebarItem {
  label: string;
  route: string;
}

export type WorkspaceIcon = 'dashboard' | 'workers' | 'control-center' | 'requirements' | 'deployments' | 'settings';

export interface WorkspaceDefinition {
  id: WorkspaceIcon;
  label: string;
  icon: WorkspaceIcon;
  defaultRoute: string;
  items: SidebarItem[];
}

export const WORKSPACES: WorkspaceDefinition[] = [
  {
    id: 'dashboard',
    label: 'Dashboard',
    icon: 'dashboard',
    defaultRoute: '/dashboard',
    items: [
      { label: 'Dashboard & Health', route: '/dashboard' }
    ]
  },
  {
    id: 'workers',
    label: 'Workers',
    icon: 'workers',
    defaultRoute: '/workers/instances',
    items: [
      { label: 'Worker Instances', route: '/workers/instances' },
      { label: 'Worker Templates', route: '/workers/templates' }
    ]
  },
  {
    id: 'control-center',
    label: 'Control Center',
    icon: 'control-center',
    defaultRoute: '/control-center/projects',
    items: [
      { label: 'Projects', route: '/control-center/projects' },
      { label: 'Worker Pool', route: '/control-center/pool' },
      { label: 'Execution Queue', route: '/control-center/queue' },
      { label: 'Executions', route: '/control-center/executions' }
    ]
  },
  {
    id: 'requirements',
    label: 'Requirement Sync',
    icon: 'requirements',
    defaultRoute: '/requirements',
    items: [
      { label: 'Requirements', route: '/requirements' },
      { label: 'Processing History', route: '/requirements/history' },
      { label: 'Design Artifacts', route: '/requirements/design-artifacts' }
    ]
  },
  {
    id: 'deployments',
    label: 'Deployments',
    icon: 'deployments',
    defaultRoute: '/deployments',
    items: [{ label: 'Applications', route: '/deployments' }]
  },
  {
    id: 'settings',
    label: 'Settings',
    icon: 'settings',
    defaultRoute: '/settings/general',
    items: [
      { label: 'General', route: '/settings/general' },
      { label: 'Integrations & Credentials', route: '/settings/integrations' },
      { label: 'System Logs', route: '/settings/logs' }
    ]
  }
];
