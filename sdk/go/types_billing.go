package terrascale

type PlanLimits struct {
	MaxRegionsPerDatabase  *int  `json:"maxRegionsPerDatabase"`
	MaxProjects            int64 `json:"maxProjects"`
	MaxDatabasesPerProject int64 `json:"maxDatabasesPerProject"`
	MaxBucketsPerProject   int64 `json:"maxBucketsPerProject"`
	MaxStorageBytes        int64 `json:"maxStorageBytes"`
	MaxMonthlyRequests     int64 `json:"maxMonthlyRequests"`
}

type FreeReadCDNPolicy struct {
	MaxAgeSeconds               int `json:"maxAgeSeconds"`
	StaleWhileRevalidateSeconds int `json:"staleWhileRevalidateSeconds"`
	ReadTokenTTLSeconds         int `json:"readTokenTtlSeconds"`
}

type BillingPlan struct {
	UsageBilling              string             `json:"usageBilling,omitempty"`
	PerMillionRequestsCents   *int               `json:"perMillionRequestsCents,omitempty"`
	PerGiBMonthCents          *int               `json:"perGiBMonthCents,omitempty"`
	PerExtraGiBMonthCents     *int               `json:"perExtraGiBMonthCents,omitempty"`
	MaxAuthorizedStorageBytes *int64             `json:"maxAuthorizedStorageBytes,omitempty"`
	FreeReadCDN               *FreeReadCDNPolicy `json:"freeReadCdn,omitempty"`
	ID                        string             `json:"id"`
	Slug                      string             `json:"slug"`
	Name                      string             `json:"name"`
	MonthlyPriceCents         int64              `json:"monthlyPriceCents"`
	Currency                  string             `json:"currency"`
	StripePriceID             string             `json:"stripePriceId,omitempty"`
	Limits                    PlanLimits         `json:"limits"`
}

type PaymentProviderInfo struct {
	ID                string           `json:"id"`
	Name              string           `json:"name"`
	Kind              string           `json:"kind"`
	Currency          string           `json:"currency"`
	SupportsRecurring bool             `json:"supportsRecurring"`
	SupportsPortal    bool             `json:"supportsPortal"`
	SupportsPix       bool             `json:"supportsPix"`
	PlanSlugs         []string         `json:"planSlugs"`
	PlanPricesCents   map[string]int64 `json:"planPricesCents,omitempty"`
}

type BillingSubscription struct {
	ID                    string     `json:"id"`
	UserID                string     `json:"userId"`
	PlanSlug              string     `json:"planSlug"`
	PlanName              string     `json:"planName"`
	Status                string     `json:"status"`
	StripeCustomerID      string     `json:"stripeCustomerId,omitempty"`
	StripeSubscriptionID  string     `json:"stripeSubscriptionId,omitempty"`
	CurrentPeriodEnd      string     `json:"currentPeriodEnd,omitempty"`
	CancelAtPeriodEnd     bool       `json:"cancelAtPeriodEnd"`
	CheckoutBlocked       *bool      `json:"checkoutBlocked,omitempty"`
	CheckoutBlockedReason string     `json:"checkoutBlockedReason,omitempty"`
	Provider              string     `json:"provider,omitempty"`
	SupportsPortal        *bool      `json:"supportsPortal,omitempty"`
	SupportsMeteredUsage  *bool      `json:"supportsMeteredUsage,omitempty"`
	Limits                PlanLimits `json:"limits"`
}

type CheckoutRequest struct {
	PlanSlug   string `json:"planSlug"`
	SuccessURL string `json:"successUrl"`
	CancelURL  string `json:"cancelUrl"`
	Provider   string `json:"provider,omitempty"`
}

type CheckoutSession struct {
	SessionID string `json:"sessionId"`
	URL       string `json:"url"`
	Provider  string `json:"provider,omitempty"`
}

type BillingPortalRequest struct {
	ReturnURL string `json:"returnUrl"`
}

type BillingPortalSession struct {
	URL string `json:"url"`
}

type ProjectUsage struct {
	ProjectID           string     `json:"projectId"`
	Period              string     `json:"period"`
	PlanSlug            string     `json:"planSlug"`
	DatabasesCount      int64      `json:"databasesCount"`
	BucketsCount        int64      `json:"bucketsCount"`
	ObjectsCount        int64      `json:"objectsCount"`
	StorageBytes        int64      `json:"storageBytes"`
	APIKeysCount        int64      `json:"apiKeysCount"`
	MonthlyRequests     int64      `json:"monthlyRequests"`
	MonthlyRowsRead     int64      `json:"monthlyRowsRead"`
	MonthlyRowsWritten  int64      `json:"monthlyRowsWritten"`
	MonthlyFrames       int64      `json:"monthlyFrames"`
	MonthlyBytesIn      int64      `json:"monthlyBytesIn"`
	MonthlyBytesOut     int64      `json:"monthlyBytesOut"`
	Limits              PlanLimits `json:"limits"`
	SubscriptionStatus  string     `json:"subscriptionStatus"`
	EffectivePlanSlug   string     `json:"effectivePlanSlug"`
	ObjectBytes         int64      `json:"objectBytes"`
	FunctionCodeBytes   int64      `json:"functionCodeBytes,omitempty"`
	DatabaseBytes       int64      `json:"databaseBytes"`
	BackupBytes         int64      `json:"backupBytes"`
	PlanOverride        bool       `json:"planOverride,omitempty"`
	RequestAlertPercent *int       `json:"requestAlertPercent,omitempty"`
	StorageAlertPercent *int       `json:"storageAlertPercent,omitempty"`
}

type RequestBudget struct {
	RateCentsPerMillion int   `json:"rateCentsPerMillion"`
	CapCents            int   `json:"capCents"`
	RequestLimit        int64 `json:"requestLimit"`
	ExtraRequests       int64 `json:"extraRequests"`
	EstimatedExtraCents int   `json:"estimatedExtraCents"`
	Stopped             bool  `json:"stopped"`
}

type SetRequestBudget struct {
	Period              string `json:"period"`
	PlanSlug            string `json:"planSlug"`
	RateCentsPerMillion int    `json:"rateCentsPerMillion"`
	CapCents            int    `json:"capCents"`
}

type StorageBudget struct {
	RateCentsPerGiBMonth int   `json:"rateCentsPerGiBMonth"`
	ExtraGiB             int   `json:"extraGiB"`
	MinExtraGiB          int   `json:"minExtraGiB"`
	MaxExtraGiB          int   `json:"maxExtraGiB"`
	IncludedBytes        int64 `json:"includedBytes"`
	StorageLimitBytes    int64 `json:"storageLimitBytes"`
	BillableBytes        int64 `json:"billableBytes"`
	BilledByteHours      int64 `json:"billedByteHours"`
	EstimatedExtraCents  int   `json:"estimatedExtraCents"`
	MaxMonthlyCents      int   `json:"maxMonthlyCents"`
}

type SetStorageBudget struct {
	PlanSlug             string `json:"planSlug"`
	RateCentsPerGiBMonth int    `json:"rateCentsPerGiBMonth"`
	ExtraGiB             int    `json:"extraGiB"`
}

type AccountUsage struct {
	EstimatedMonthlyCostCents *int64         `json:"estimatedMonthlyCostCents,omitempty"`
	RequestBudget             *RequestBudget `json:"requestBudget,omitempty"`
	StorageBudget             *StorageBudget `json:"storageBudget,omitempty"`
	RequestAlertPercent       *int           `json:"requestAlertPercent,omitempty"`
	StorageAlertPercent       *int           `json:"storageAlertPercent,omitempty"`
	SpendingCapsBlockedReason string         `json:"spendingCapsBlockedReason,omitempty"`
	UserID                    string         `json:"userId"`
	Period                    string         `json:"period"`
	PlanSlug                  string         `json:"planSlug"`
	EffectivePlanSlug         string         `json:"effectivePlanSlug"`
	SubscriptionStatus        string         `json:"subscriptionStatus"`
	ProjectsCount             int64          `json:"projectsCount"`
	DatabasesCount            int64          `json:"databasesCount"`
	BucketsCount              int64          `json:"bucketsCount"`
	ObjectsCount              int64          `json:"objectsCount"`
	APIKeysCount              int64          `json:"apiKeysCount"`
	ObjectBytes               int64          `json:"objectBytes"`
	FunctionCodeBytes         int64          `json:"functionCodeBytes,omitempty"`
	DatabaseBytes             int64          `json:"databaseBytes"`
	BackupBytes               int64          `json:"backupBytes"`
	StorageBytes              int64          `json:"storageBytes"`
	MonthlyRequests           int64          `json:"monthlyRequests"`
	MonthlyRowsRead           int64          `json:"monthlyRowsRead"`
	MonthlyRowsWritten        int64          `json:"monthlyRowsWritten"`
	MonthlyFrames             int64          `json:"monthlyFrames"`
	MonthlyBytesIn            int64          `json:"monthlyBytesIn"`
	MonthlyBytesOut           int64          `json:"monthlyBytesOut"`
	Limits                    PlanLimits     `json:"limits"`
	Items                     []ProjectUsage `json:"items"`
}

type SetProjectPlanRequest struct {
	PlanSlug string `json:"planSlug"`
	Note     string `json:"note,omitempty"`
}

type ProjectPlanOverrideInfo struct {
	ProjectID   string     `json:"projectId"`
	ProjectName string     `json:"projectName,omitempty"`
	OwnerID     string     `json:"ownerId,omitempty"`
	PlanSlug    string     `json:"planSlug"`
	PlanName    string     `json:"planName"`
	Limits      PlanLimits `json:"limits"`
	GrantedBy   string     `json:"grantedBy"`
	UpdatedAt   string     `json:"updatedAt"`
	Note        string     `json:"note,omitempty"`
}
