package health

import (
	"encoding/json"
	"net/http"

	"github.com/ReelBolt/reelbolt/config"
	"github.com/gorilla/mux"
)

func RegisterHealthRoutes(router *mux.Router) {
	router.HandleFunc("/health", healthCheckHandler).Methods("GET")
}

func healthCheckHandler(w http.ResponseWriter, r *http.Request) {
	w.WriteHeader(http.StatusOK)
	_ = json.NewEncoder(w).Encode(map[string]string{"status": "ok", "version": config.Version})
}
