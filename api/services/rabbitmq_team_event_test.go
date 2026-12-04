package services

import (
	"encoding/json"
	"strings"
	"testing"

	amqp "github.com/rabbitmq/amqp091-go"
)

func TestProjectTeamEventMapsAliasesToNamesAndDropsIds(t *testing.T) {
	msg := `{"executionId":"11111111-1111-1111-1111-111111111111","sequence":7,"kind":"note",
		"author":"m1","text":"@m1 asked m2 to re-check clip 22222222-2222-2222-2222-222222222222 and item it_9 (0123456789abcdef) cc @ghost",
		"names":{"m1":"Maya the editor","m2":"Sam the colorist"},
		"offeredIds":["it_9","22222222-2222-2222-2222-222222222222"],"itemId":"it_9","stationKey":"secret"}`
	out, execID, ok := projectTeamEvent(json.RawMessage(msg))
	if !ok || execID != "11111111-1111-1111-1111-111111111111" {
		t.Fatalf("projected = %v, exec = %q", ok, execID)
	}
	var got map[string]any
	if err := json.Unmarshal(out, &got); err != nil {
		t.Fatal(err)
	}
	if got["author"] != "Maya the editor" {
		t.Errorf("author = %v", got["author"])
	}
	text, _ := got["text"].(string)
	if !strings.Contains(text, "Maya the editor asked Sam the colorist") {
		t.Errorf("aliases not mapped: %q", text)
	}
	for _, leaked := range []string{"it_9", "0123456789abcdef", "ghost"} {
		if strings.Contains(text, leaked) {
			t.Errorf("%q reached the browser: %q", leaked, text)
		}
	}
	if strings.Contains(text, "2222") || strings.Contains(string(out), "offeredIds") || strings.Contains(string(out), "stationKey") || strings.Contains(string(out), "itemId") {
		t.Errorf("an id or an engine field reached the browser: %s", out)
	}
	for key := range got {
		switch key {
		case "executionId", "sequence", "kind", "author", "text":
		default:
			t.Errorf("unexpected key %q", key)
		}
	}
}

func TestProjectTeamEventDropsWhatCannotBeScoped(t *testing.T) {
	for name, msg := range map[string]string{
		"no execution": `{"sequence":1,"kind":"turn","text":"x"}`,
		"unknown kind": `{"executionId":"e","sequence":1,"kind":"secret","text":"x"}`,
		"no sequence":  `{"executionId":"e","kind":"turn","text":"x"}`,
		"not json":     `nope`,
	} {
		if _, _, ok := projectTeamEvent(json.RawMessage(msg)); ok {
			t.Errorf("%s: should have been dropped", name)
		}
	}
}

func TestProjectTeamEventUnknownAliasIsNotShownAsAnId(t *testing.T) {
	out, _, ok := projectTeamEvent(json.RawMessage(`{"executionId":"e","sequence":2,"kind":"directionAck","fromCustomer":true,"text":"Got it\u200b, \u0007warmer","names":{}}`))
	if !ok {
		t.Fatal("dropped")
	}
	var got teamEventPayload
	_ = json.Unmarshal(out, &got)
	if got.Text != "Got it, warmer" || !got.FromCustomer {
		t.Errorf("payload = %+v", got)
	}
}

func TestTeamEventExchangeIsHubOnly(t *testing.T) {
	if !contains(hubOnlyExchanges(), exchangeTeamEvent) || contains(sharedExchanges(), exchangeTeamEvent) {
		t.Error("the team event must be relayed on the private hub queue only")
	}
}

func TestHeldProjectTeamEventsNeverReachTheHub(t *testing.T) {
	body := []byte(`{"executionId":"11111111-1111-1111-1111-111111111111","sequence":3,"kind":"preview","author":"Maya","title":"Opening still"}`)

	original := teamEventProjectHeld
	defer func() { teamEventProjectHeld = original }()

	ch, ok := Hub.Subscribe("team-hold-test")
	if !ok {
		t.Fatal("could not subscribe")
	}
	defer Hub.Unsubscribe(ch)

	// A held project: the preview and every other team event is dropped.
	teamEventProjectHeld = func(string) bool { return true }
	dispatchMessage(amqp.Delivery{Exchange: exchangeTeamEvent, Body: body}, true)
	select {
	case evt := <-ch:
		t.Fatalf("a held project's team event reached the hub: %+v", evt)
	default:
	}

	// The same event for a project with no hold is relayed.
	teamEventProjectHeld = func(string) bool { return false }
	dispatchMessage(amqp.Delivery{Exchange: exchangeTeamEvent, Body: body}, true)
	select {
	case evt := <-ch:
		if evt.Type != eventTypeTeamEvent {
			t.Errorf("type = %q", evt.Type)
		}
	default:
		t.Fatal("an unheld project's team event was not relayed")
	}
}

func TestTeamEventHoldFailsClosedWithoutADatabase(t *testing.T) {
	if !teamEventProjectHeld("11111111-1111-1111-1111-111111111111") {
		t.Error("an unreadable hold marker must hold")
	}
}
