// Package internalauth is the Go API's private session-cache surface. Like /internal/mail it is
// not routed by nginx and needs the shared INTERNAL_API_TOKEN.
package internalauth

import (
	"crypto/subtle"
	"encoding/json"
	"net/http"
	"strings"

	"github.com/ReelBolt/reelbolt/config"
	"github.com/ReelBolt/reelbolt/middleware"
	"github.com/google/uuid"
	"github.com/gorilla/mux"
)

// RegisterRoutes mounts POST /internal/auth/evict on the root router.
func RegisterRoutes(router *mux.Router) {
	router.HandleFunc("/internal/auth/evict", handleEvict).Methods("POST")
}

type evictRequest struct {
	UserID         string `json:"userId,omitempty"`
	OrganizationID string `json:"organizationId,omitempty"`
}

var (
	token             = func() string { return config.Cfg.InternalAPIToken }
	evictUser         = middleware.InvalidateUser
	evictOrganization = middleware.InvalidateOrganization
)

func authorized(header string) bool {
	secret := strings.TrimSpace(token())
	const prefix = "Bearer "
	if secret == "" || !strings.HasPrefix(header, prefix) {
		return false
	}
	presented := strings.TrimSpace(strings.TrimPrefix(header, prefix))
	return subtle.ConstantTimeCompare([]byte(presented), []byte(secret)) == 1
}

func handleEvict(w http.ResponseWriter, r *http.Request) {
	if strings.TrimSpace(token()) == "" {
		http.Error(w, `{"error":"not found"}`, http.StatusNotFound)
		return
	}
	if !authorized(r.Header.Get("Authorization")) {
		http.Error(w, `{"error":"unauthorized"}`, http.StatusUnauthorized)
		return
	}
	var req evictRequest
	if err := json.NewDecoder(http.MaxBytesReader(w, r.Body, 4<<10)).Decode(&req); err != nil {
		http.Error(w, `{"error":"invalid request body"}`, http.StatusBadRequest)
		return
	}
	userID, userErr := uuid.Parse(req.UserID)
	orgID, orgErr := uuid.Parse(req.OrganizationID)
	if userErr != nil && orgErr != nil {
		http.Error(w, `{"error":"userId or organizationId is required"}`, http.StatusBadRequest)
		return
	}
	if userErr == nil {
		evictUser(userID)
	}
	if orgErr == nil {
		evictOrganization(orgID)
	}
	w.WriteHeader(http.StatusNoContent)
}
