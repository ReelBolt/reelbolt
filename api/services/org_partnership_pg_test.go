package services

import (
	"context"
	"fmt"
	"os"
	"strings"
	"testing"

	"github.com/google/uuid"
	"gorm.io/driver/postgres"
	"gorm.io/gorm"
	"gorm.io/gorm/logger"

	"github.com/ReelBolt/reelbolt/database"
)

func pgPartnershipDB(t *testing.T) *gorm.DB {
	t.Helper()
	raw := os.Getenv("REELBOLT_TEST_PG")
	if raw == "" {
		t.Skip("REELBOLT_TEST_PG is not set; skipping the PostgreSQL HasActivePartnership test")
	}
	db, err := gorm.Open(postgres.Open(pgDSN(raw)), &gorm.Config{Logger: logger.Default.LogMode(logger.Silent)})
	if err != nil {
		t.Fatalf("connect: %v", err)
	}
	sqlDB, err := db.DB()
	if err != nil {
		t.Fatal(err)
	}
	sqlDB.SetMaxOpenConns(1)
	schema := "partnership_" + strings.ReplaceAll(uuid.NewString(), "-", "")
	if err := db.Exec("CREATE SCHEMA " + schema).Error; err != nil {
		t.Fatalf("create schema: %v", err)
	}
	t.Cleanup(func() {
		db.Exec("DROP SCHEMA " + schema + " CASCADE")
		sqlDB.Close()
	})
	if err := db.Exec(fmt.Sprintf("SET search_path TO %s", schema)).Error; err != nil {
		t.Fatalf("set search_path: %v", err)
	}
	old := database.DB
	database.DB = db
	t.Cleanup(func() { database.DB = old })
	return db
}

func TestHasActivePartnershipRunsTheRealQuery(t *testing.T) {
	db := pgPartnershipDB(t)
	store := GormOrgStore{}
	ctx := context.Background()
	active, archived, none := uuid.New(), uuid.New(), uuid.New()

	t.Run("table missing is no partner without error", func(t *testing.T) {
		got, err := store.HasActivePartnership(ctx, active)
		if err != nil || got {
			t.Fatalf("got (%v, %v), want (false, nil)", got, err)
		}
	})

	if err := db.Exec(`CREATE TABLE affiliate_partners (organization_id uuid NOT NULL, archived_at timestamptz NULL)`).Error; err != nil {
		t.Fatalf("create table: %v", err)
	}
	if err := db.Exec(`INSERT INTO affiliate_partners (organization_id, archived_at) VALUES (?, NULL), (?, now())`, active, archived).Error; err != nil {
		t.Fatalf("insert: %v", err)
	}

	cases := []struct {
		name string
		org  uuid.UUID
		want bool
	}{
		{"active partner", active, true},
		{"archived partner", archived, false},
		{"no row", none, false},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			got, err := store.HasActivePartnership(ctx, c.org)
			if err != nil || got != c.want {
				t.Fatalf("got (%v, %v), want (%v, nil)", got, err, c.want)
			}
		})
	}
}

func TestDeleteOrgClearsTheArchivedPartnerLink(t *testing.T) {
	db := pgPartnershipDB(t)
	store := GormOrgStore{}
	ctx := context.Background()
	if err := db.Exec(`CREATE TABLE organizations (id uuid PRIMARY KEY, deleted_at timestamptz NULL, updated_at timestamptz NULL)`).Error; err != nil {
		t.Fatalf("create organizations: %v", err)
	}
	archived, other := uuid.New(), uuid.New()

	t.Run("table missing still soft-deletes", func(t *testing.T) {
		if err := db.Exec(`INSERT INTO organizations (id) VALUES (?)`, archived).Error; err != nil {
			t.Fatal(err)
		}
		if err := store.DeleteOrg(ctx, archived); err != nil {
			t.Fatalf("DeleteOrg: %v", err)
		}
		var deleted bool
		db.Raw(`SELECT deleted_at IS NOT NULL FROM organizations WHERE id = ?`, archived).Scan(&deleted)
		if !deleted {
			t.Fatal("organization was not soft-deleted")
		}
	})

	t.Run("archived link is cleared and others are kept", func(t *testing.T) {
		if err := db.Exec(`CREATE TABLE affiliate_partners (organization_id uuid NULL, archived_at timestamptz NULL)`).Error; err != nil {
			t.Fatal(err)
		}
		gone := uuid.New()
		if err := db.Exec(`INSERT INTO organizations (id) VALUES (?), (?)`, gone, other).Error; err != nil {
			t.Fatal(err)
		}
		if err := db.Exec(`INSERT INTO affiliate_partners (organization_id, archived_at) VALUES (?, now()), (?, NULL)`, gone, other).Error; err != nil {
			t.Fatal(err)
		}
		if err := store.DeleteOrg(ctx, gone); err != nil {
			t.Fatalf("DeleteOrg: %v", err)
		}
		var linked, kept int
		db.Raw(`SELECT count(*) FROM affiliate_partners WHERE organization_id = ?`, gone).Scan(&linked)
		db.Raw(`SELECT count(*) FROM affiliate_partners WHERE organization_id = ?`, other).Scan(&kept)
		if linked != 0 || kept != 1 {
			t.Fatalf("linked=%d kept=%d, want 0 and 1", linked, kept)
		}
	})

	t.Run("active partner on the deleted organization keeps its link", func(t *testing.T) {
		racing := uuid.New()
		if err := db.Exec(`INSERT INTO organizations (id) VALUES (?)`, racing).Error; err != nil {
			t.Fatal(err)
		}
		if err := db.Exec(`INSERT INTO affiliate_partners (organization_id, archived_at) VALUES (?, NULL)`, racing).Error; err != nil {
			t.Fatal(err)
		}
		if err := store.DeleteOrg(ctx, racing); err != nil {
			t.Fatalf("DeleteOrg: %v", err)
		}
		var kept int
		db.Raw(`SELECT count(*) FROM affiliate_partners WHERE organization_id = ? AND archived_at IS NULL`, racing).Scan(&kept)
		if kept != 1 {
			t.Fatalf("active partner links = %d, want 1", kept)
		}
	})
}
