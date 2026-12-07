package version

var Version = "dev"

func UserAgent() string {
	return "reelbolt-cli/" + Version
}
