import { Routes } from '@angular/router';
import { OverviewDashboardComponent } from './workspaces/overview/overview-dashboard.component';
import { SystemHealthComponent } from './workspaces/overview/system-health.component';
import { WorkersOverviewComponent } from './workspaces/workers/workers-overview.component';
import { WorkerTemplatesComponent } from './workspaces/workers/worker-templates.component';
import { WorkerInstancesComponent } from './workspaces/workers/worker-instances.component';
import { WorkerInstanceDetailComponent } from './workspaces/workers/worker-instance-detail.component';
import { AiAccountsComponent } from './workspaces/workers/ai-accounts.component';
import { EnvironmentToolsComponent } from './workspaces/workers/environment-tools.component';
import { UsageQuotaComponent } from './workspaces/workers/usage-quota.component';
import { ControlCenterOverviewComponent } from './workspaces/control-center/control-center-overview.component';
import { ProjectsComponent } from './workspaces/control-center/projects.component';
import { ProjectDetailComponent } from './workspaces/control-center/project-detail.component';
import { WorkerPoolComponent } from './workspaces/control-center/worker-pool.component';
import { ExecutionQueueComponent } from './workspaces/control-center/execution-queue.component';
import { ExecutionsComponent } from './workspaces/control-center/executions.component';
import { ReqOverviewComponent } from './workspaces/requirements/req-overview.component';
import { ReqIncomingComponent } from './workspaces/requirements/req-incoming.component';
import { ReqHistoryComponent } from './workspaces/requirements/req-history.component';
import { ReqMappingComponent } from './workspaces/requirements/req-mapping.component';
import { SettingsGeneralComponent } from './workspaces/settings/settings-general.component';
import { SettingsIntegrationsComponent } from './workspaces/settings/settings-integrations.component';
import { SettingsCredentialsComponent } from './workspaces/settings/settings-credentials.component';
import { SettingsLogsComponent } from './workspaces/settings/settings-logs.component';

export const routes: Routes = [
  { path: '', redirectTo: 'overview/dashboard', pathMatch: 'full' },

  { path: 'overview/dashboard', component: OverviewDashboardComponent },
  { path: 'overview/health', component: SystemHealthComponent },

  { path: 'workers/overview', component: WorkersOverviewComponent },
  { path: 'workers/templates', component: WorkerTemplatesComponent },
  { path: 'workers/instances', component: WorkerInstancesComponent },
  { path: 'workers/instances/:id', component: WorkerInstanceDetailComponent },
  { path: 'workers/accounts', component: AiAccountsComponent },
  { path: 'workers/environment', component: EnvironmentToolsComponent },
  { path: 'workers/quota', component: UsageQuotaComponent },

  { path: 'control-center/overview', component: ControlCenterOverviewComponent },
  { path: 'control-center/projects', component: ProjectsComponent },
  { path: 'control-center/projects/:id', component: ProjectDetailComponent },
  { path: 'control-center/pool', component: WorkerPoolComponent },
  { path: 'control-center/queue', component: ExecutionQueueComponent },
  { path: 'control-center/executions', component: ExecutionsComponent },

  { path: 'requirements/overview', component: ReqOverviewComponent },
  { path: 'requirements/incoming', component: ReqIncomingComponent },
  { path: 'requirements/history', component: ReqHistoryComponent },
  { path: 'requirements/mapping', component: ReqMappingComponent },

  { path: 'settings/general', component: SettingsGeneralComponent },
  { path: 'settings/integrations', component: SettingsIntegrationsComponent },
  { path: 'settings/credentials', component: SettingsCredentialsComponent },
  { path: 'settings/logs', component: SettingsLogsComponent },

  { path: '**', redirectTo: 'overview/dashboard' }
];
