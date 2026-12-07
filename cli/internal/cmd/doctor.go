package cmd

import (
	"context"
	"encoding/json"
	"fmt"
	"net/http"
	"os"
	"strings"

	"github.com/spf13/cobra"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
	"github.com/ReelBolt/reelbolt/cli/internal/httpx"
	"github.com/ReelBolt/reelbolt/cli/internal/openapi"
	"github.com/ReelBolt/reelbolt/cli/internal/verbs"
	"github.com/ReelBolt/reelbolt/cli/internal/version"
)

const openAPIPath = "/api/public/v1/openapi.json"

type DoctorReport struct {
	Compatible      bool     `json:"compatible"`
	Version         string   `json:"version"`
	Path            string   `json:"path"`
	Server          string   `json:"server"`
	OpenAPIVersion  string   `json:"openapiVersion"`
	Scopes          []string `json:"scopes"`
	Proxy           string   `json:"proxy"`
	Reason          string   `json:"reason,omitempty"`
	ErrorCode       string   `json:"errorCode,omitempty"`
	Missing         []string `json:"missing,omitempty"`
	SpecChanged     bool     `json:"specChanged"`
	GeneratedDigest string   `json:"generatedDigest"`
	LiveDigest      string   `json:"liveDigest,omitempty"`
	Reachable       bool     `json:"reachable"`
	SignedIn        bool     `json:"signedIn"`
}

func (r DoctorReport) text() string {
	var builder strings.Builder
	fmt.Fprintf(&builder, "version: %s\npath: %s\nserver: %s\nreachable: %t\nopenapiVersion: %s\nproxy: %s\nsignedIn: %t\nscopes: %s\ncompatible: %t",
		r.Version, r.Path, r.Server, r.Reachable, r.OpenAPIVersion, r.Proxy, r.SignedIn, strings.Join(r.Scopes, ","), r.Compatible)
	return builder.String()
}

func (a *app) doctorCommand() *cobra.Command {
	return &cobra.Command{
		Use:   "doctor",
		Short: "Report the CLI version, server, proxy and API reachability",
		Args:  cobra.NoArgs,
		RunE: func(cmd *cobra.Command, _ []string) error {
			return a.runDoctor(cmd.Context())
		},
	}
}

func (a *app) runDoctor(ctx context.Context) error {
	cfg, client, err := a.setup("doctor")
	if err != nil {
		return err
	}
	probe := httpx.Request{Method: http.MethodGet, Path: openAPIPath}
	if cfg.DryRun {
		dryClient, err := a.authenticatedClient(ctx, cfg)
		if err != nil {
			return err
		}
		preview, err := dryClient.Preview(probe)
		if err != nil {
			return err
		}
		return a.out.Result("doctor", preview)
	}
	executable, _ := os.Executable()
	report := DoctorReport{
		Version: version.Version,
		Path:    executable,
		Server:  cfg.Server.String(),
		Scopes:  []string{},
		Proxy:   client.ProxySource(),
	}
	var live *openapi.Document
	var parseErr error
	response, err := client.Do(ctx, probe)
	if err == nil {
		report.Reachable = response.Status == http.StatusOK || response.Status == http.StatusUnauthorized
		if response.Status == http.StatusOK {
			report.OpenAPIVersion = openAPIVersion(response.Body)
			live, parseErr = openapi.Parse(response.Body)
		}
		if !report.Reachable {
			err = response.Err()
			if err == nil {
				err = exitcode.New(exitcode.Network, "unexpected_status", fmt.Sprintf("the server answered HTTP %d for the API description", response.Status))
			}
		}
		if report.Reachable {
			a.fillDoctorAuth(ctx, cfg, &report)
		}
		if err == nil && response.Status == http.StatusOK {
			err = judgeCompatibility(&report, live, parseErr)
		}
	}
	if writeErr := a.out.Result("doctor", doctorResult(a.flags.JSON, report)); writeErr != nil {
		return writeErr
	}
	return err
}

func judgeCompatibility(report *DoctorReport, live *openapi.Document, parseErr error) error {
	if parseErr != nil || live == nil {
		report.Reason = "the API description could not be read, so compatibility is unknown"
		return nil
	}
	liveRoutes := make(map[string]string, len(live.Operations))
	for _, op := range live.Operations {
		liveRoutes[op.Name] = op.Method + " " + op.Path
	}
	expected := map[string]string{}
	for _, op := range verbs.Operations {
		expected[op.Name] = op.Method + " " + op.Path
	}
	var missing []string
	for _, name := range verbs.RequiredOperations() {
		if route, ok := liveRoutes[name]; !ok || route != expected[name] {
			missing = append(missing, name)
		}
	}
	report.GeneratedDigest = verbs.SpecDigest
	report.LiveDigest = live.Digest
	report.SpecChanged = live.Digest != verbs.SpecDigest || live.Version != verbs.SpecVersion
	report.Compatible = report.SignedIn && len(missing) == 0
	if len(missing) > 0 {
		report.ErrorCode = "cli_openapi_outdated"
		report.Missing = missing
		return exitcode.New(exitcode.Usage, "cli_openapi_outdated", "the server does not offer operations this CLI needs: "+strings.Join(missing, ", "))
	}
	return nil
}

func doctorResult(asJSON bool, report DoctorReport) any {
	if asJSON {
		return report
	}
	return report.text()
}

func openAPIVersion(body []byte) string {
	var document struct {
		Info struct {
			Version string `json:"version"`
		} `json:"info"`
	}
	if json.Unmarshal(body, &document) != nil {
		return ""
	}
	return document.Info.Version
}
