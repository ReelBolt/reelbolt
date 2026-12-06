package verbs

import "context"

func Invoke(ctx context.Context, host Host, label, operation string, options CallOptions) error {
	session, err := host.Open(ctx, label)
	if err != nil {
		return err
	}
	if session.DryRun() {
		preview, err := session.Preview(operation, options)
		if err != nil {
			return err
		}
		return host.Emit(label, preview)
	}
	reply, err := session.Send(ctx, operation, options)
	if err != nil {
		return err
	}
	return host.Emit(label, reply.Result)
}
