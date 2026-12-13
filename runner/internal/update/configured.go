package update

import (
	"github.com/ReelBolt/reelbolt/runner/internal/config"
)

// NewConfiguredUpdater builds the updater a running runner uses from its
// configuration: channel, update host, development hosts and device, plus the
// release download root this build was stamped with.
func NewConfiguredUpdater(cfg *config.Config, version string, logf func(format string, args ...any)) (*Updater, error) {
	channel, err := ParseChannel(cfg.UpdateChannelOr())
	if err != nil {
		return nil, err
	}
	keys, err := TrustedKeys()
	if err != nil {
		return nil, err
	}
	install, err := CurrentInstall()
	if err != nil {
		return nil, err
	}
	return &Updater{
		Host: &Host{
			BaseURL:     cfg.UpdateBaseURL,
			Channel:     channel,
			DevHosts:    cfg.DevUpdateHosts,
			ReleaseBase: ReleaseDownloadBase,
		},
		Keys:     keys,
		Platform: CurrentPlatform(version, cfg.DeviceID),
		Install:  install,
		Log:      logf,
	}, nil
}
