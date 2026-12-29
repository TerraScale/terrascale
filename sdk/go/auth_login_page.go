package terrascale

import (
	"context"
	"net/http"
)

type LoginPageBranding struct {
	BrandName  string `json:"brandName"`
	LogoURL    string `json:"logoUrl"`
	Accent     string `json:"accent"`
	Theme      string `json:"theme"`
	Layout     string `json:"layout"`
	Heading    string `json:"heading"`
	Subtitle   string `json:"subtitle"`
	AsideTitle string `json:"asideTitle"`
	AsideBody  string `json:"asideBody"`
	TermsURL   string `json:"termsUrl"`
	PrivacyURL string `json:"privacyUrl"`
}

type LoginPageMethods struct {
	Password  bool `json:"password"`
	EmailCode bool `json:"emailCode"`
	MagicLink bool `json:"magicLink"`
	Passkey   bool `json:"passkey"`
	Google    bool `json:"google"`
	GitHub    bool `json:"gitHub"`
}

type LoginPageSettings struct {
	ProjectID        string            `json:"projectId"`
	Customized       bool              `json:"customized"`
	Branding         LoginPageBranding `json:"branding"`
	Methods          LoginPageMethods  `json:"methods"`
	AvailableMethods []string          `json:"availableMethods"`
	UpdatedAt        string            `json:"updatedAt,omitempty"`
}

type updateLoginPageBody struct {
	Branding LoginPageBranding `json:"branding"`
	Methods  LoginPageMethods  `json:"methods"`
}

type LoginPageClient struct {
	t         *transport
	projectID string
}

func (a *AuthClient) LoginPage(projectID string) *LoginPageClient {
	return &LoginPageClient{t: a.t, projectID: projectID}
}

func (l *LoginPageClient) ProjectID() string {
	return l.projectID
}

func (l *LoginPageClient) path() (string, error) {
	return pathOf("projects", l.projectID, "auth", "page")
}

func (l *LoginPageClient) Get(ctx context.Context) (*LoginPageSettings, error) {
	path, err := l.path()
	if err != nil {
		return nil, err
	}
	return fetchJSON[LoginPageSettings](ctx, l.t, &call{method: http.MethodGet, path: path})
}

func (l *LoginPageClient) Update(ctx context.Context, branding LoginPageBranding, methods LoginPageMethods) (*LoginPageSettings, error) {
	path, err := l.path()
	if err != nil {
		return nil, err
	}
	body := &updateLoginPageBody{Branding: branding, Methods: methods}
	return fetchJSON[LoginPageSettings](ctx, l.t, &call{method: http.MethodPut, path: path, json: body, idem: true})
}

func (l *LoginPageClient) Reset(ctx context.Context) (*LoginPageSettings, error) {
	path, err := l.path()
	if err != nil {
		return nil, err
	}
	return fetchJSON[LoginPageSettings](ctx, l.t, &call{method: http.MethodDelete, path: path, idem: true})
}
