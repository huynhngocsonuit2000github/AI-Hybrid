export interface SidebarItem {
  label: string;
  route: string;
}

export interface WorkspaceDefinition {
  id: 'overview' | 'workers' | 'control-center' | 'requirements' | 'settings';
  label: string;
  shortCode: string;
  defaultRoute: string;
  items: SidebarItem[];
}

export const WORKSPACES: WorkspaceDefinition[] = [
  {
    id: 'overview',
    label: 'Overview',
    shortCode: 'OV',
    defaultRoute: '/overview/dashboard',
    items: [
      { label: 'Global Dashboard', route: '/overview/dashboard' },
      { label: 'System Health', route: '/overview/health' }
    ]
  },
  {
    id: 'workers',
    label: 'Workers',
    shortCode: 'WK',
    defaultRoute: '/workers/instances',
    items: [
      { label: 'Overview', route: '/workers/overview' },
      { label: 'Worker Templates', route: '/workers/templates' },
      { label: 'Worker Instances', route: '/workers/instances' }
    ]
  },
  {
    id: 'control-center',
    label: 'Control Center',
    shortCode: 'CC',
    defaultRoute: '/control-center/projects',
    items: [
      { label: 'Overview', route: '/control-center/overview' },
      { label: 'Projects', route: '/control-center/projects' },
      { label: 'Worker Pool', route: '/control-center/pool' },
      { label: 'Execution Queue', route: '/control-center/queue' },
      { label: 'Executions', route: '/control-center/executions' }
    ]
  },
  {
    id: 'requirements',
    label: 'Requirement Sync',
    shortCode: 'RS',
    defaultRoute: '/requirements/overview',
    items: [
      { label: 'Overview', route: '/requirements/overview' },
      { label: 'Incoming Requirements', route: '/requirements/incoming' },
      { label: 'Processing History', route: '/requirements/history' },
      { label: 'Jira Mapping', route: '/requirements/mapping' }
    ]
  },
  {
    id: 'settings',
    label: 'Settings',
    shortCode: 'ST',
    defaultRoute: '/settings/general',
    items: [
      { label: 'General', route: '/settings/general' },
      { label: 'Integrations', route: '/settings/integrations' },
      { label: 'Credentials', route: '/settings/credentials' },
      { label: 'System Logs', route: '/settings/logs' }
    ]
  }
];
