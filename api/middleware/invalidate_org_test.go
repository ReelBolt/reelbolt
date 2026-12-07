package middleware

import (
	"testing"
	"time"

	"github.com/google/uuid"
)

func TestInvalidateOrganization_DropsOnlyThatOrganization(t *testing.T) {
	a := NewAuthMiddleware(nil, time.Minute)
	orgA, orgB, user := uuid.New(), uuid.New(), uuid.New()
	a.cache[membershipCacheKey{user, orgA}] = membershipCacheEntry{}
	a.cache[membershipCacheKey{user, orgB}] = membershipCacheEntry{}

	a.InvalidateOrganization(orgA)

	if _, ok := a.cache[membershipCacheKey{user, orgA}]; ok {
		t.Fatal("the suspended organization stayed cached")
	}
	if _, ok := a.cache[membershipCacheKey{user, orgB}]; !ok {
		t.Fatal("another organization was dropped")
	}
}
