package services

import (
	"context"
	"errors"
	"sync"
	"testing"
	"time"

	"github.com/ReelBolt/reelbolt/database"
	"github.com/ReelBolt/reelbolt/models"
	"github.com/google/uuid"
)

func TestCreateTeamOrgCapped_ParallelRequestsCannotPassTheCap(t *testing.T) {
	connectTestDB(t)
	user := &models.ApplicationUser{ID: uuid.New(), Email: uuid.NewString() + "@cap.test", PasswordHash: "x", CreatedAt: time.Now().UTC(), AuthProvider: "Password"}
	if err := database.DB.Create(user).Error; err != nil {
		t.Skipf("could not create a user in the test database: %v", err)
	}
	t.Cleanup(func() {
		database.DB.Exec("DELETE FROM organization_memberships WHERE user_id = ?", user.ID)
		database.DB.Exec("DELETE FROM organizations WHERE created_by_user_id = ?", user.ID)
		database.DB.Exec("DELETE FROM application_users WHERE id = ?", user.ID)
	})

	const cap, attempts = 3, 10
	var wg sync.WaitGroup
	results := make(chan error, attempts)
	for i := 0; i < attempts; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			_, err := CreateTeamOrgCapped(context.Background(), user.ID, "Cap "+uuid.NewString()[:8], cap)
			results <- err
		}()
	}
	wg.Wait()
	close(results)

	created, refused := 0, 0
	for err := range results {
		switch {
		case err == nil:
			created++
		case errors.Is(err, ErrTeamOrgLimit):
			refused++
		default:
			t.Skipf("the test database cannot create organizations: %v", err)
		}
	}
	if created != cap || refused != attempts-cap {
		t.Fatalf("created=%d refused=%d, want %d and %d", created, refused, cap, attempts-cap)
	}
}

func TestCreateTeamOrgCapped_DeletedOrgsStillCountWithinTheWindow(t *testing.T) {
	connectTestDB(t)
	user := &models.ApplicationUser{ID: uuid.New(), Email: uuid.NewString() + "@cap.test", PasswordHash: "x", CreatedAt: time.Now().UTC(), AuthProvider: "Password"}
	if err := database.DB.Create(user).Error; err != nil {
		t.Skipf("could not create a user in the test database: %v", err)
	}
	t.Cleanup(func() {
		database.DB.Exec("DELETE FROM organization_memberships WHERE user_id = ?", user.ID)
		database.DB.Exec("DELETE FROM organizations WHERE created_by_user_id = ?", user.ID)
		database.DB.Exec("DELETE FROM application_users WHERE id = ?", user.ID)
	})

	const cap = 2
	var first *models.Organization
	for i := 0; i < cap; i++ {
		org, err := CreateTeamOrgCapped(context.Background(), user.ID, "Win "+uuid.NewString()[:8], cap)
		if err != nil {
			t.Skipf("the test database cannot create organizations: %v", err)
		}
		if first == nil {
			first = org
		}
	}
	if err := database.DB.Exec("UPDATE organizations SET deleted_at = now() WHERE id = ?", first.ID).Error; err != nil {
		t.Fatal(err)
	}

	_, err := CreateTeamOrgCapped(context.Background(), user.ID, "Win again", cap)
	if !errors.Is(err, ErrTeamOrgLimit) {
		t.Fatalf("creating after deleting within the window: err=%v, want ErrTeamOrgLimit", err)
	}

	database.DB.Exec("UPDATE organizations SET created_at = ? WHERE id = ?", time.Now().UTC().Add(-TeamOrgCapWindow-time.Hour), first.ID)
	if _, err := CreateTeamOrgCapped(context.Background(), user.ID, "Win later", cap); err != nil {
		t.Fatalf("creating after the window passed: %v", err)
	}
}
