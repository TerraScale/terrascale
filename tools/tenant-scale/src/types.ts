export type JsonObject = Record<string, unknown>;

export type LatencyStats = {
  readonly samples: number;
  readonly minMs: number;
  readonly p50Ms: number;
  readonly p95Ms: number;
  readonly maxMs: number;
  readonly meanMs: number;
  readonly requestsPerOp: number;
  readonly rowsReturned: number;
};

export type ProcessSnapshot = {
  readonly rssBytes: number;
  readonly workingSetBytes: number;
  readonly fdCount: number;
  readonly openDbFdCount: number;
  readonly openDbFiles: readonly string[];
  readonly engineOpenDatabases: number;
  readonly diskDbFileCount: number;
  readonly activeReplicationDatabases: number;
};

export type ColdOpenAudit = {
  readonly beforeEngineOpen: number;
  readonly afterEngineOpen: number;
  readonly beforeOpenDbFds: number;
  readonly afterOpenDbFds: number;
  readonly beforeDiskDbFiles: number;
  readonly afterDiskDbFiles: number;
  readonly coldOpensDetected: number;
  readonly newlyOpenedFiles: readonly string[];
};

export type StoreSeparationCheck = {
  readonly platformSplit: boolean;
  readonly systemDbPath: string;
  readonly authDbPath: string;
  readonly dashboardDbPath: string;
  readonly metricsDbPath: string;
  readonly sampleTenantDbPath: string;
  readonly distinctFiles: boolean;
};

export type SignupBurstReport = {
  readonly requested: number;
  readonly concurrency: number;
  readonly succeeded: number;
  readonly failed: number;
  readonly totalMs: number;
  readonly throughputPerSec: number;
  readonly latency: LatencyStats;
};

export type SchemaRolloutReport = {
  readonly previewColdOpens: number;
  readonly previewStates: Readonly<Record<string, number>>;
  readonly batch1Applied: number;
  readonly batch1DurationMs: number;
  readonly retrySkippedAlreadyApplied: number;
  readonly retryNewlyApplied: number;
  readonly retryPendingCold: number;
  readonly retryDurationMs: number;
  readonly interruptedResumedCleanly: boolean;
};

export type SingleDbRestoreReport = {
  readonly backupId: string;
  readonly backupDurationMs: number;
  readonly restoreDurationMs: number;
  readonly restoreEpoch: number;
  readonly targetRewound: boolean;
  readonly siblingUntouched: boolean;
  readonly siblingColdOpens: number;
  readonly postBackupWritesMs: number;
};

export type DatabaseCapacitySnapshot = {
  readonly used: number | null;
  readonly limit: number | null;
  readonly standard: number | null;
  readonly tenant: number | null;
  readonly people: number | null;
  readonly personal: number | null;
};

export type DirectoryScaleVerification = {
  readonly capacityExpected: DatabaseCapacitySnapshot;
  readonly capacityObserved: DatabaseCapacitySnapshot;
  readonly capacityCountsMatched: boolean;
  readonly pagedTenantsChecked: number;
  readonly pagedTenantsHaveCountsAndNames: boolean;
  readonly tenantIdSearchMatched: boolean;
  readonly crossTenantRowsChecked: number;
  readonly crossTenantFiltersMatched: boolean;
  readonly crossTenantEntriesHaveHumanNames: boolean;
  readonly summariesAndStorageStatesValid: boolean;
  readonly resolveBatchCount: number;
  readonly resolveBatchMatched: boolean;
  readonly acrossTenantsWithTenantIdRejected: boolean;
  readonly allPassed: boolean;
};

export type ScaleTierReport = {
  readonly label: string;
  readonly tenantCount: number;
  readonly personTenants: number;
  readonly dbsPerTenant: number;
  readonly totalTenantDbs: number;
  readonly personalDbs: number;
  readonly ordinaryDbs: number;
  readonly coldResidencyRows: number;
  readonly analyticsHourRows: number;
  readonly seedDurationMs: number;
  readonly freshBootMs: number;
  readonly seededStartupMs: number;
  readonly stores: StoreSeparationCheck;
  readonly systemIndexes: Readonly<Record<string, readonly string[]>>;
  readonly processBeforeQueries: ProcessSnapshot;
  readonly processAfterQueries: ProcessSnapshot;
  readonly coldOpenAudit: ColdOpenAudit;
  readonly directoryVerification: DirectoryScaleVerification;
  readonly http: Readonly<Record<string, LatencyStats>>;
  readonly signupBurst: SignupBurstReport;
  readonly schemaRollout: SchemaRolloutReport;
  readonly singleDbRestore: SingleDbRestoreReport;
  readonly queryPlans: Readonly<Record<string, readonly string[]>>;
};

export type ReplicationScaleReport = {
  readonly platformSplit: boolean;
  readonly seededTenants: number;
  readonly seededDbs: number;
  readonly node1StartupMs: number;
  readonly node2StartupMs: number;
  readonly tenantCreateLagMs: number;
  readonly hotWriteLagMs: number;
  readonly singleDbRestoreLagMs: number;
  readonly statusEndpointLatency: LatencyStats;
  readonly node1ActiveDatabases: number;
  readonly node2ActiveDatabases: number;
  readonly node1OpenDatabases: number;
  readonly node2OpenDatabases: number;
  readonly node1RssBytes: number;
  readonly node2RssBytes: number;
};

export type BenchConfig = {
  readonly serverDll: string;
  readonly smallTenants: number;
  readonly largeTenants: number;
  readonly dbsPerTenant: number;
  readonly ordinaryDbs: number;
  readonly samples: number;
  readonly warmup: number;
  readonly burstCount: number;
  readonly burstConcurrency: number;
  readonly analyticsDbs: number;
  readonly runReplication: boolean;
  readonly jsonOut: string | undefined;
};

export type FullBenchReport = {
  readonly serverDll: string;
  readonly timestamp: string;
  readonly config: BenchConfig;
  readonly tiers: readonly ScaleTierReport[];
  readonly replication: ReplicationScaleReport | null;
  readonly goals: {
    readonly fiftyRowsInAtMostTwoRequests: boolean;
    readonly crossTenantDirectoryAndCountsPassed: boolean;
    readonly restoreAndRolloutPassed: boolean;
    readonly zeroColdOpens: boolean;
    readonly regionalP95Under500Ms: boolean;
  };
};
