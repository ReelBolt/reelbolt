package services

import (
	"encoding/json"
	"github.com/ReelBolt/reelbolt/database"
	"regexp"
	"sort"
	"strings"
	"unicode"
	"unicode/utf8"
)

// WorkflowTeamEvent is the team's live conversation for the run page (docs/design/shared-project-engine.md,
// "The customer in the room"). Unlike WorkflowStepChatTurn it has no StepOrder and no raw MentionedIds. It is
// PROJECTED, never relayed verbatim: the producer may carry aliases and offered ids that mean something to
// the engine, and a browser must only ever read names and prose.
const (
	exchangeTeamEvent = "ReelBolt.Shared.IntegrationEvents:WorkflowTeamEvent"
	// eventTypeTeamEvent is the SSE event type the run page listens for.
	eventTypeTeamEvent = "team.event"

	maxTeamEventText    = 4000
	maxTeamEventName    = 80
	maxTeamEventAliases = 64
)

// teamEventProjectHeld reports whether the run's project carries an output hold. Team text and preview stills are outputs of
// the run, so a held project's team events never reach a browser, the same gate the film uses. It is a variable so a test can
// replace the database read. It FAILS CLOSED: an unreadable marker, an unknown run or a missing database holds. This is the
// conservative form (any marker holds); the API's OutputGate decides finer cases for the film itself.
var teamEventProjectHeld = func(executionID string) bool {
	if database.DB == nil {
		return true
	}
	var held bool
	row := database.DB.Raw(`SELECT p.csam_output_hold_at IS NOT NULL
  OR EXISTS (SELECT 1 FROM project_files f WHERE f.project_id = p.id AND f.csam_status = 'Quarantined')
FROM workflow_executions e JOIN projects p ON p.id = e.project_id WHERE e.id = ?::uuid`, executionID).Row()
	if row == nil || row.Scan(&held) != nil {
		return true
	}
	return held
}

// teamEventKinds is the closed set of kinds a browser is sent; anything else is dropped.
var teamEventKinds = map[string]bool{
	"turn": true, "board": true, "note": true, "directionAck": true, "question": true, "preview": true,
}

var teamGUIDPattern = regexp.MustCompile(`(?i)[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}`)

// teamEventPayload is what reaches the browser: a sequence, a kind, the author's NAME, prose in which
// aliases have become names, and the preview's title. No ids, no aliases, no storage keys.
type teamEventPayload struct {
	ExecutionID  string          `json:"executionId"`
	Sequence     int64           `json:"sequence"`
	Kind         string          `json:"kind"`
	Author       string          `json:"author,omitempty"`
	Text         string          `json:"text,omitempty"`
	Title        string          `json:"title,omitempty"`
	FromCustomer bool            `json:"fromCustomer,omitempty"`
	OccurredAt   json.RawMessage `json:"occurredAt,omitempty"`
}

// projectTeamEvent maps a WorkflowTeamEvent message to the payload a browser may read, and the execution it
// belongs to. Contract with the producer (fields matched case-insensitively): executionId, sequence, kind,
// author (an alias or a name), text, title, fromCustomer, occurredAt, and names: an object alias -> display
// name for every alias the event mentions. An alias with no name is removed, never shown. Offered ids are
// never read from the message, and any id-shaped value left in the prose is removed. A message without an
// execution id, a sequence, or a known kind is dropped (ok=false).
func projectTeamEvent(payload json.RawMessage) (json.RawMessage, string, bool) {
	fields, err := decodeMessageFields(payload)
	if err != nil {
		return nil, "", false
	}
	executionID := messageString(fields, "executionid")
	if executionID == "" {
		return nil, "", false
	}
	kind := messageString(fields, "kind")
	if !teamEventKinds[kind] {
		return nil, "", false
	}
	var sequence int64
	if raw, ok := fields["sequence"]; !ok || json.Unmarshal(raw, &sequence) != nil || sequence <= 0 {
		return nil, "", false
	}

	names := teamEventNames(fields["names"])
	var fromCustomer bool
	if raw, ok := fields["fromcustomer"]; ok {
		_ = json.Unmarshal(raw, &fromCustomer)
	}

	out := teamEventPayload{
		ExecutionID:  executionID,
		Sequence:     sequence,
		Kind:         kind,
		Author:       teamAliasToName(messageString(fields, "author"), names, maxTeamEventName),
		Text:         teamAliasToName(messageString(fields, "text"), names, maxTeamEventText),
		Title:        teamAliasToName(messageString(fields, "title"), names, maxTeamEventName),
		FromCustomer: fromCustomer,
		OccurredAt:   fields["occurredat"],
	}
	projected, err := json.Marshal(out)
	if err != nil {
		return nil, "", false
	}
	return projected, executionID, true
}

// teamEventNames reads the alias -> name map, bounded, with every name cleaned and id-free.
func teamEventNames(raw json.RawMessage) map[string]string {
	names := map[string]string{}
	if len(raw) == 0 {
		return names
	}
	var in map[string]string
	if json.Unmarshal(raw, &in) != nil {
		return names
	}
	keys := make([]string, 0, len(in))
	for alias := range in {
		keys = append(keys, alias)
	}
	sort.Strings(keys)
	for _, alias := range keys {
		if len(names) >= maxTeamEventAliases {
			break
		}
		name := cleanTeamText(in[alias], maxTeamEventName)
		if alias != "" && name != "" {
			names[alias] = name
		}
	}
	return names
}

var teamWordPattern = regexp.MustCompile(`@?[\p{L}\p{N}_]+`)

// teamAliasToName replaces every alias token (a word, optionally written @alias) with its name, removes
// id-shaped text, drops control characters and caps the length. An author that is itself an alias becomes
// its name. An alias is a word; one with other characters is not recognised and stays as written prose.
func teamAliasToName(text string, names map[string]string, limit int) string {
	if text == "" {
		return ""
	}
	if name, ok := names[text]; ok {
		return name
	}
	text = teamWordPattern.ReplaceAllStringFunc(text, func(token string) string {
		if name, ok := names[strings.TrimPrefix(token, "@")]; ok {
			return name
		}
		// An alias written as @alias that has no name is dropped, never shown as it is.
		if strings.HasPrefix(token, "@") {
			return ""
		}
		return token
	})
	return cleanTeamText(text, limit)
}

// teamIDLikePattern is text shaped like an engine id that is not a GUID: a long hex run (a content-key item id is 16 hex
// characters) or a short prefix, an underscore and a number or hex run (it_9, m_3f2a).
var teamIDLikePattern = regexp.MustCompile(`(?i)\b(?:[a-z]{1,6}_[0-9a-f]*[0-9][0-9a-f]*|[0-9a-f]{12,})\b`)

func cleanTeamText(text string, limit int) string {
	// Cap first so the patterns below never run over an unbounded string.
	if utf8.RuneCountInString(text) > limit*2 {
		text = string([]rune(text)[:limit*2])
	}
	text = teamGUIDPattern.ReplaceAllString(text, "")
	text = teamIDLikePattern.ReplaceAllString(text, "")
	var b strings.Builder
	for _, r := range text {
		if r == '\n' || r == '\t' || (!unicode.IsControl(r) && !unicode.Is(unicode.Cf, r)) {
			b.WriteRune(r)
		}
	}
	text = strings.Join(strings.Fields(strings.ReplaceAll(b.String(), "\t", " ")), " ")
	if utf8.RuneCountInString(text) > limit {
		text = string([]rune(text)[:limit])
	}
	return strings.TrimSpace(text)
}
