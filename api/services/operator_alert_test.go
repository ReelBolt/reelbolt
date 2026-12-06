package services

import (
	"strings"
	"testing"
)

func TestOperatorAlertRendersPerKind(t *testing.T) {
	m := NewSMTPMailer(MailerConfig{PublicBaseURL: "https://reelbolt.ai"})
	cases := map[string]string{
		AlertBackupFailed:       "ReelBolt alert: nightly database backup failed",
		AlertBackupMissing:      "ReelBolt alert: nightly database backup is missing",
		AlertBackupUnverifiable: "ReelBolt alert: nightly database backup could not be checked",
	}
	for kind, subject := range cases {
		r, err := m.Render("ops@example.com", TemplateOperatorAlert, MailData{Alert: &OperatorAlert{
			Kind: kind, ObservedAt: "2026-11-27 06:30 UTC", LastBackup: "dumps/x-1.tar.age", AgeHours: 27,
			Detail: "<b>boom</b>\nline2", Host: "vm-reelbolt-control",
		}})
		if err != nil {
			t.Fatalf("%s: %v", kind, err)
		}
		if r.Subject != subject {
			t.Errorf("%s: subject %q", kind, r.Subject)
		}
		for _, want := range []string{"dumps/x-1.tar.age", "27", "vm-reelbolt-control", "2026-11-27 06:30 UTC", "docs/postgres-backups.md"} {
			if !strings.Contains(r.Text, want) || !strings.Contains(r.HTML, want) {
				t.Errorf("%s: missing %q", kind, want)
			}
		}
		if strings.Contains(r.HTML, "<b>boom") || strings.Contains(r.Text, "\nline2") {
			t.Errorf("%s: detail not escaped/single-line", kind)
		}
	}
}

func TestOperatorAlertRefusesBadInputAndBounds(t *testing.T) {
	m := NewSMTPMailer(MailerConfig{PublicBaseURL: "https://reelbolt.ai"})
	if _, err := m.Render("ops@example.com", TemplateOperatorAlert, MailData{}); err == nil {
		t.Error("nil alert rendered")
	}
	if _, err := m.Render("ops@example.com", TemplateOperatorAlert, MailData{Alert: &OperatorAlert{Kind: "other"}}); err == nil {
		t.Error("unknown kind rendered")
	}
	s := (&OperatorAlert{Kind: AlertBackupFailed, AgeHours: 1 << 30, Detail: strings.Repeat("é", 500)}).Sanitized()
	if s.AgeHours != 100000 || len([]rune(s.Detail)) != 200 {
		t.Errorf("not bounded: %d %d", s.AgeHours, len([]rune(s.Detail)))
	}
	if (&OperatorAlert{AgeHours: -50}).Sanitized().AgeHours != -1 {
		t.Error("age not clamped to -1")
	}
	r, err := m.Render("ops@example.com", TemplateOperatorAlert, MailData{Alert: &OperatorAlert{Kind: AlertBackupMissing, AgeHours: -1}})
	if err != nil || !strings.Contains(r.Text, "unknown") || !strings.Contains(r.Text, "none found") {
		t.Errorf("unknown age/backup: %v %q", err, r.Text)
	}
}

func TestOperatorAlertPQProbeFailed(t *testing.T) {
	m := NewSMTPMailer(MailerConfig{PublicBaseURL: "https://reelbolt.ai"})
	if !ValidAlertKind(AlertPQProbeFailed) {
		t.Fatal("pq_probe_failed not valid")
	}
	r, err := m.Render("ops@example.com", TemplateOperatorAlert, MailData{Alert: &OperatorAlert{
		Kind: AlertPQProbeFailed, ObservedAt: "2026-12-06 01:00 UTC", AgeHours: -1, Detail: "pq-probe: FAIL", Host: "vm1",
	}})
	if err != nil {
		t.Fatal(err)
	}
	if r.Subject != "ReelBolt alert: post-quantum transport probe failed" {
		t.Errorf("subject %q", r.Subject)
	}
	for _, body := range []string{r.Text, r.HTML} {
		for _, want := range []string{"vm1", "pq-probe: FAIL", "reelbolt-pq-probe.service"} {
			if !strings.Contains(body, want) {
				t.Errorf("missing %q", want)
			}
		}
		if strings.Contains(body, "postgres-backups") || strings.Contains(body, "none found") {
			t.Error("backup wording leaked")
		}
	}
}
