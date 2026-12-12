package exitcode

import (
	"encoding/json"
	"errors"
)

const (
	OK          = 0
	Unexpected  = 1
	Usage       = 2
	Auth        = 3
	Refused     = 4
	Network     = 5
	Unavailable = 6
)

type Error struct {
	Exit    int
	Code    string
	Message string
	Detail  json.RawMessage
	Err     error
}

func (e *Error) Error() string {
	return e.Message
}

func (e *Error) Unwrap() error {
	return e.Err
}

func New(exit int, code, message string) *Error {
	return &Error{Exit: exit, Code: code, Message: message}
}

func Wrap(exit int, code string, err error) *Error {
	return &Error{Exit: exit, Code: code, Message: err.Error(), Err: err}
}

func As(err error) *Error {
	var target *Error
	if errors.As(err, &target) {
		return target
	}
	return nil
}

func Ensure(err error) *Error {
	if err == nil {
		return nil
	}
	if typed := As(err); typed != nil {
		return typed
	}
	return Wrap(Unexpected, "unexpected", err)
}

func From(err error) int {
	if err == nil {
		return OK
	}
	typed := As(err)
	if typed == nil || typed.Exit == OK {
		return Unexpected
	}
	return typed.Exit
}

func CodeOf(err error) string {
	if typed := As(err); typed != nil {
		return typed.Code
	}
	return "unexpected"
}
