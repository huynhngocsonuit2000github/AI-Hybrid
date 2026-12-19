export type DeploymentMode = 'GitHubPages' | 'DockerCompose';

export interface DeploymentOptions {
  mode: DeploymentMode;
  sourceBranch: string;
  environment: string;
  autoDeploy: boolean;
  autoBootstrap: boolean;
  autoApprove?: boolean;
  targetAuthorized: boolean;
  publishKnowledge: boolean;
  publishUrl: boolean;
  preferredWorkerId: string | null;
  readinessFiles: string[];
  probes: { path: string; expectedContent?: string }[];
  environmentVariables: Record<string, string>;
  secretReferences: Record<string, string>;
  localPort: number;
  maxRecoveryAttempts: number;
}

export interface DeploymentConfiguration extends Omit<DeploymentOptions, 'readinessFiles' | 'probes' | 'environmentVariables' | 'secretReferences'> {
  id: string;
  projectId: string;
  repositoryUrl: string;
  status: string;
  currentJobId?: string;
  currentCommitSha?: string;
  previousCommitSha?: string;
  applicationUrl?: string;
  lastDeploymentAt?: number;
  readinessFilesJson: string;
  probesJson: string;
  environmentJson: string;
  secretReferencesJson: string;
}

export interface DeploymentJob {
  id: string;
  deploymentId: string;
  workerId?: string;
  operation: string;
  trigger: string;
  status: string;
  targetCommitSha?: string;
  previousCommitSha?: string;
  errorMessage?: string;
  pullRequestUrl?: string;
  reviewSummary?: string;
  sourcePullRequestNumber?: number;
  applicationUrl?: string;
  buildStatus: string;
  deploymentStatus: string;
  verificationStatus: string;
  verificationJson: string;
  servicesJson: string;
  knowledgeStatus: string;
  knowledgeError?: string;
  knowledgePullRequestUrl?: string;
  planJson?: string;
  logs: string;
  retryCount: number;
  runAfter?: number;
  createdAt: number;
  startedAt?: number;
  completedAt?: number;
}

export interface DeploymentTarget {
  configuration: DeploymentConfiguration;
  projectName: string;
  secrets: string[];
  latest?: DeploymentJob;
}

export interface DeploymentPlan {
  stack: string[];
  services: string[];
  dependencies: string[];
  existingFiles: string[];
  architecture: string;
  environmentVariables: string[];
  risks: string[];
  files: { path: string; content: string }[];
  reusedFiles?: { path: string; content: string }[];
  pages?: { directory: string; output: string; build: string };
  composeFile?: string;
  rootCause?: string;
  requiresExplicitApproval: boolean;
}

export interface DeploymentEvidence {
  check: string;
  passed: boolean;
  detail: string;
}

export interface DeploymentRuntime {
  containers: { name: string; state: string; health: string }[];
  resources: string;
}
