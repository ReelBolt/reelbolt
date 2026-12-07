package services

// Closed set of operator_alert kinds.
const (
	AlertBackupFailed       = "backup_failed"
	AlertBackupMissing      = "backup_missing"
	AlertBackupUnverifiable = "backup_unverifiable"
	AlertPQProbeFailed      = "pq_probe_failed"
)

const alertMaxAgeHours = 100000

// OperatorAlert is the structured body of the operator_alert mail (the nightly backup missed-run alert).
type OperatorAlert struct {
	Kind       string `json:"kind"`
	ObservedAt string `json:"observedAt"`
	LastBackup string `json:"lastBackup"`
	AgeHours   int    `json:"ageHours"`
	Detail     string `json:"detail"`
	Host       string `json:"host"`
}

// ValidAlertKind reports whether kind is one of the closed set of alert kinds.
func ValidAlertKind(kind string) bool {
	switch kind {
	case AlertBackupFailed, AlertBackupMissing, AlertBackupUnverifiable, AlertPQProbeFailed:
		return true
	}
	return false
}

// Sanitized returns a bounded, single-line copy of a; the receiver is not modified. Kind is kept as is
// (it is validated against the closed set, never sanitised into one).
func (a *OperatorAlert) Sanitized() *OperatorAlert {
	age := a.AgeHours
	if age < -1 {
		age = -1
	}
	if age > alertMaxAgeHours {
		age = alertMaxAgeHours
	}
	return &OperatorAlert{
		Kind:       a.Kind,
		ObservedAt: digestLine(a.ObservedAt),
		LastBackup: digestLine(a.LastBackup),
		AgeHours:   age,
		Detail:     digestLine(a.Detail),
		Host:       digestLine(a.Host),
	}
}
