package openapi

import (
	"context"
	"fmt"
	"net/http"
	"sync"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
	"github.com/ReelBolt/reelbolt/cli/internal/httpx"
)

const SpecPath = "/api/public/v1/openapi.json"

type Cache struct {
	mu        sync.Mutex
	documents map[string]*Document
}

func NewCache() *Cache {
	return &Cache{documents: map[string]*Document{}}
}

func (c *Cache) Fetch(ctx context.Context, client *httpx.Client, origin string) (*Document, error) {
	response, err := client.Do(ctx, httpx.Request{Method: http.MethodGet, Path: SpecPath})
	if err != nil {
		return nil, err
	}
	if response.Status != http.StatusOK {
		if failure := response.Err(); failure != nil {
			return nil, failure
		}
		return nil, exitcode.New(exitcode.Network, "openapi_unavailable", fmt.Sprintf("the server answered HTTP %d for the API description", response.Status))
	}
	key := origin + "|" + Digest(response.Body)
	c.mu.Lock()
	defer c.mu.Unlock()
	if cached, ok := c.documents[key]; ok {
		return cached, nil
	}
	document, err := Parse(response.Body)
	if err != nil {
		return nil, exitcode.Wrap(exitcode.Network, "openapi_invalid", err)
	}
	c.documents[key] = document
	return document, nil
}
