package oauth

import (
	"fmt"
	"html/template"

	"github.com/ReelBolt/reelbolt/models"
	"github.com/ReelBolt/reelbolt/services"
)

type consentText struct {
	Lang               string
	TitlePrefix        template.HTML
	ConnectPrefix      template.HTML
	ListingFormat      string
	Lede               template.HTML
	OrgLabel           template.HTML
	RoleLabel          template.HTML
	GrantsIntro        template.HTML
	AdminChip          template.HTML
	AdminGrantedLead   template.HTML
	AdminGrantedBody   template.HTML
	AdminRequestedPre  template.HTML
	AdminRequestedNot  template.HTML
	AdminRequestedPost template.HTML
	Allow              template.HTML
	Deny               template.HTML
	FootFormat         string
	WorkspaceWord      string
	KindSuffix         string
	UnknownRole        string
	kinds              map[string]string
	roles              map[string]string
	scopes             map[string]string
}

var consentTextEnglish = consentText{
	Lang:               "en",
	TitlePrefix:        "Authorize",
	ConnectPrefix:      "Connect",
	ListingFormat:      "Connecting through the %s connector directory.",
	Lede:               "This application is asking to connect to ReelBolt. It will act as you, and everything it does is recorded against your account.",
	OrgLabel:           "Authorizing as",
	RoleLabel:          "Your role:",
	GrantsIntro:        "It will be able to:",
	AdminChip:          "Admin",
	AdminGrantedLead:   "This includes administrative access.",
	AdminGrantedBody:   "You switched admin tools on for MCP in your settings, so this application can also change your workspace's agents and, on a deployment you administer, its inference providers.",
	AdminRequestedPre:  "It also asked for administrative access, which is",
	AdminRequestedNot:  "not",
	AdminRequestedPost: "being granted: admin tools are switched off in your settings.",
	Allow:              "Allow",
	Deny:               "Deny",
	FootFormat:         "Signed in as %s. Approving sends you back to %s. You can revoke this access at any time in your ReelBolt settings.",
	WorkspaceWord:      "Workspace",
	KindSuffix:         " workspace",
	UnknownRole:        "unknown",
	scopes:             consentScopeDescriptions,
}

var consentTextItalian = consentText{
	Lang:               "it",
	TitlePrefix:        "Autorizza",
	ConnectPrefix:      "Collega",
	ListingFormat:      "Connessione tramite la directory dei connettori di %s.",
	Lede:               "Questa applicazione chiede di collegarsi a ReelBolt. Agirà a tuo nome e tutto ciò che fa viene registrato sul tuo account.",
	OrgLabel:           "Autorizzazione come",
	RoleLabel:          "Il tuo ruolo:",
	GrantsIntro:        "Potrà:",
	AdminChip:          "Admin",
	AdminGrantedLead:   "Questo include l'accesso amministrativo.",
	AdminGrantedBody:   "Hai attivato gli strumenti di amministrazione per MCP nelle impostazioni, quindi questa applicazione può anche modificare gli agenti del tuo spazio di lavoro e, su un'installazione che amministri, i suoi provider di inferenza.",
	AdminRequestedPre:  "La richiesta include anche l'accesso amministrativo, che",
	AdminRequestedNot:  "non",
	AdminRequestedPost: "viene concesso: gli strumenti di amministrazione sono disattivati nelle tue impostazioni.",
	Allow:              "Consenti",
	Deny:               "Nega",
	FootFormat:         "Accesso effettuato come %s. Approvando, torni a %s. Puoi revocare questo accesso in qualsiasi momento nelle impostazioni di ReelBolt.",
	WorkspaceWord:      "Spazio di lavoro",
	KindSuffix:         "",
	UnknownRole:        "sconosciuto",
	kinds: map[string]string{
		models.OrgKindPersonal: "Spazio di lavoro personale",
		models.OrgKindTeam:     "Spazio di lavoro del team",
		models.OrgKindPlatform: "Spazio di lavoro della piattaforma",
	},
	roles: map[string]string{
		models.OrgRoleOwner:   "Proprietario",
		models.OrgRoleAdmin:   "Amministratore",
		models.OrgRoleMember:  "Membro",
		models.OrgRoleBilling: "Fatturazione",
	},
	scopes: map[string]string{
		services.OAuthScopeAssistantTools: "Usare gli strumenti dell'assistente di ReelBolt a tuo nome: leggere i tuoi progetti, flussi di lavoro e file, proporre modifiche ed eseguire flussi di lavoro.",
		services.OAuthScopeAssistantAdmin: "Usare anche gli strumenti amministrativi dell'assistente: gestire i provider di inferenza, leggere il report di calibrazione delle decisioni e assegnare competenze agli agenti del tuo spazio di lavoro.",
		services.OAuthScopeRunsWatch:      "Vedere se le tue esecuzioni sono in attesa, in corso, concluse o fallite e a che punto sono. Non può avviare esecuzioni, modificare nulla né leggere i tuoi file.",
	},
}

func consentTextFor(lang string) consentText {
	if lang == "it" {
		return consentTextItalian
	}
	return consentTextEnglish
}

func (t consentText) kindLabel(kind string) string {
	if kind == "" {
		return t.WorkspaceWord
	}
	if label, ok := t.kinds[kind]; ok {
		return label
	}
	return kind + t.KindSuffix
}

func (t consentText) roleLabel(role string) string {
	if role == "" {
		return t.UnknownRole
	}
	if label, ok := t.roles[role]; ok {
		return label
	}
	return role
}

func (t consentText) describe(granted []string) []consentScope {
	out := make([]consentScope, 0, len(granted))
	for _, s := range granted {
		out = append(out, consentScope{Name: s, Description: t.scopes[s]})
	}
	return out
}

func fillHTML(format string, args ...string) template.HTML {
	escaped := make([]any, len(args))
	for i, a := range args {
		escaped[i] = template.HTMLEscapeString(a)
	}
	return template.HTML(fmt.Sprintf(format, escaped...))
}
