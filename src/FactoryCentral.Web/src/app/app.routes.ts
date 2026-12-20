import { Routes } from '@angular/router';
import { OverviewDashboardComponent } from './workspaces/overview/overview-dashboard.component';
import { WorkerTemplatesComponent } from './workspaces/workers/worker-templates.component';
import { WorkerInstancesComponent } from './workspaces/workers/worker-instances.component';
import { WorkerInstanceDetailComponent } from './workspaces/workers/worker-instance-detail.component';
import { ProjectsComponent } from './workspaces/control-center/projects.component';
import { ProjectDetailComponent } from './workspaces/control-center/project-detail.component';
import { WorkerPoolComponent } from './workspaces/control-center/worker-pool.component';
import { ExecutionQueueComponent } from './workspaces/control-center/execution-queue.component';
import { ExecutionsComponent } from './workspaces/control-center/executions.component';
import { RequirementsWorkspaceComponent } from './workspaces/requirements/requirements-workspace.component';
import { ReqHistoryComponent } from './workspaces/requirements/req-history.component';
import { SettingsGeneralComponent } from './workspaces/settings/settings-general.component';
import { SettingsIntegrationsComponent } from './workspaces/settings/settings-integrations.component';
import { SettingsLogsComponent } from './workspaces/settings/settings-logs.component';

export const routes: Routes = [
  { path: '', redirectTo: 'dashboard', pathMatch: 'full' },

  { path: 'dashboard', component: OverviewDashboardComponent },
  { path: 'overview/dashboard', redirectTo: 'dashboard', pathMatch: 'full' },
  { path: 'overview/health', redirectTo: 'dashboard', pathMatch: 'full' },

  { path: 'workers/overview', redirectTo: 'workers/instances', pathMatch: 'full' },
  { path: 'workers/templates', component: WorkerTemplatesComponent },
  { path: 'workers/instances', component: WorkerInstancesComponent },
  { path: 'workers/instances/:id', component: WorkerInstanceDetailComponent },

  { path: 'control-center/overview', redirectTo: 'control-center/projects', pathMatch: 'full' },
  { path: 'control-center/projects', component: ProjectsComponent },
  { path: 'control-center/projects/:id', component: ProjectDetailComponent },
  { path: 'control-center/pool', component: WorkerPoolComponent },
  { path: 'control-center/queue', component: ExecutionQueueComponent },
  { path: 'control-center/executions', component: ExecutionsComponent },

  { path: 'requirements', component: RequirementsWorkspaceComponent },
  { path: 'requirements/overview', redirectTo: '/requirements', pathMatch: 'full' },
  { path: 'requirements/incoming', redirectTo: '/requirements', pathMatch: 'full' },
  { path: 'requirements/history', component: ReqHistoryComponent },
  { path: 'requirements/design-artifacts', loadComponent: () => import('./workspaces/requirements/design-uploads.component').then(m => m.DesignUploadsComponent) },
  { path: 'requirements/mapping', redirectTo: '/control-center/projects', pathMatch: 'full' },

  { path: 'deployments', loadComponent: () => import('./workspaces/deployments/deployments.component').then(m => m.DeploymentsComponent) },

  { path: 'settings/general', component: SettingsGeneralComponent },
  { path: 'settings/integrations', component: SettingsIntegrationsComponent },
  { path: 'settings/credentials', redirectTo: '/settings/integrations', pathMatch: 'full' },
  { path: 'settings/logs', component: SettingsLogsComponent },

  { path: '**', redirectTo: 'dashboard' }
];
