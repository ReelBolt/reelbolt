package deviceapi

import (
	"context"
	"net/http"
)

type CloudPlan struct {
	ID   string `json:"id"`
	Name string `json:"name"`
}

type CloudFeatures struct {
	Voice           bool `json:"voice"`
	VideoGeneration bool `json:"videoGeneration"`
	ImageGeneration bool `json:"imageGeneration"`
}

type CloudAccount struct {
	BillingEnabled bool          `json:"billingEnabled"`
	Plan           CloudPlan     `json:"plan"`
	BalanceCredits float64       `json:"balanceCredits"`
	Features       CloudFeatures `json:"features"`
}

func (c *Client) CloudAccount(ctx context.Context) (CloudAccount, error) {
	var out CloudAccount
	err := c.do(ctx, http.MethodGet, "/api/v1/device/cloud/account", nil, &out)
	return out, err
}
