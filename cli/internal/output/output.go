package output

import (
	"encoding/json"
	"fmt"
	"io"
	"sort"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

type Writer struct {
	Out     io.Writer
	Err     io.Writer
	JSON    bool
	Quiet   bool
	Verbose bool
	wrote   bool
}

type successEnvelope struct {
	OK        bool   `json:"ok"`
	Operation string `json:"operation"`
	Result    any    `json:"result"`
}

type failureEnvelope struct {
	OK        bool   `json:"ok"`
	Operation string `json:"operation"`
	Error     any    `json:"error"`
}

func (w *Writer) Wrote() bool {
	return w.wrote
}

func (w *Writer) Result(operation string, result any, ids ...string) error {
	w.wrote = true
	if w.JSON {
		return w.line(successEnvelope{OK: true, Operation: operation, Result: result})
	}
	if w.Quiet {
		if len(ids) == 0 {
			ids = idsOf(result)
		}
		for _, id := range ids {
			if _, err := fmt.Fprintln(w.Out, id); err != nil {
				return err
			}
		}
		return nil
	}
	switch value := result.(type) {
	case string:
		_, err := fmt.Fprintln(w.Out, value)
		return err
	case json.RawMessage:
		_, err := fmt.Fprintln(w.Out, string(value))
		return err
	}
	return w.line(result)
}

func (w *Writer) Failure(operation string, err error) {
	typed := exitcode.Ensure(err)
	fmt.Fprintf(w.Err, "error [%s]: %s\n", typed.Code, typed.Message)
	if !w.JSON {
		w.printExtras(typed.Detail)
	}
	if !w.JSON || w.wrote {
		return
	}
	w.wrote = true
	var detail any = map[string]string{"code": typed.Code, "message": typed.Message}
	if len(typed.Detail) > 0 {
		detail = typed.Detail
	}
	_ = w.line(failureEnvelope{OK: false, Operation: operation, Error: detail})
}

func (w *Writer) Debugf(format string, args ...any) {
	if w.Verbose {
		fmt.Fprintf(w.Err, format+"\n", args...)
	}
}

func (w *Writer) line(value any) error {
	encoded, err := json.Marshal(value)
	if err != nil {
		return exitcode.Wrap(exitcode.Unexpected, "encode_failed", err)
	}
	_, err = fmt.Fprintln(w.Out, string(encoded))
	return err
}

func idsOf(result any) []string {
	encoded, err := json.Marshal(result)
	if err != nil {
		return nil
	}
	var decoded any
	if json.Unmarshal(encoded, &decoded) != nil {
		return nil
	}
	return collectIDs(decoded)
}

func collectIDs(value any) []string {
	var ids []string
	switch typed := value.(type) {
	case []any:
		for _, item := range typed {
			ids = append(ids, collectIDs(item)...)
		}
	case map[string]any:
		if id, ok := typed["id"].(string); ok && id != "" {
			ids = append(ids, id)
		}
		if list, ok := typed["ids"].([]any); ok {
			for _, item := range list {
				if id, ok := item.(string); ok && id != "" {
					ids = append(ids, id)
				}
			}
		}
	}
	return ids
}

func (w *Writer) printExtras(detail json.RawMessage) {
	var members map[string]any
	if len(detail) == 0 || json.Unmarshal(detail, &members) != nil {
		return
	}
	names := make([]string, 0, len(members))
	for name := range members {
		if name != "code" && name != "message" {
			names = append(names, name)
		}
	}
	sort.Strings(names)
	for _, name := range names {
		encoded, err := json.Marshal(members[name])
		if err == nil {
			fmt.Fprintf(w.Err, "  %s: %s\n", name, encoded)
		}
	}
}
