package verbs

type Param struct {
	Name     string
	Flag     string
	Alias    string
	Type     string
	Required bool
	Enum     []string
}

type Operation struct {
	Name         string
	Entity       string
	Verb         string
	Method       string
	Path         string
	Summary      string
	Example      string
	PathParams   []Param
	QueryParams  []Param
	HasBody      bool
	BodyRequired bool
	Scopes       []string
	Aliases      []string
}
