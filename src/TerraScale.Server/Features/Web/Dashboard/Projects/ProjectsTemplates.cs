using System.Globalization;
using System.Text;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;

namespace TerraScale.Server.Features.Web.Dashboard.Projects;

public static class ProjectsTemplates
{
    private const string NamePattern = "^[a-z][a-z0-9_]{0,62}$";

    public static string ResolveActiveProjectId(IReadOnlyList<ProjectInfo> projects, string requested)
    {
        ArgumentNullException.ThrowIfNull(projects);
        for (var i = 0; i < projects.Count; i++)
        {
            if (projects[i].Id == requested)
            {
                return requested;
            }
        }

        return projects.Count > 0 ? projects[0].Id : string.Empty;
    }

    public static string ViewSignals(string activeProjectId) =>
        $"{{\"activeTab\":\"projects\",\"activeProjectId\":{WebHtml.JsString(activeProjectId)}}}";

    public static string CreatedSignals(string activeProjectId) =>
        $"{{\"activeTab\":\"projects\",\"activeProjectId\":{WebHtml.JsString(activeProjectId)},\"newProjectName\":\"\"}}";

    public static IResult ViewStream(IReadOnlyList<ProjectInfo> projects, string activeProjectId, string signalsJson) =>
        DatastarSse.Stream((sse, cancellationToken) => PatchViewAsync(sse, projects, activeProjectId, signalsJson, cancellationToken));

    public static IResult ViewStream(
        IReadOnlyList<ProjectInfo> projects,
        string activeProjectId,
        string signalsJson,
        string toastKind,
        string toastMessage) =>
        DatastarSse.Stream(async (sse, cancellationToken) =>
        {
            await PatchViewAsync(sse, projects, activeProjectId, signalsJson, cancellationToken);
            await DatastarSse.PatchToastAsync(sse, toastKind, toastMessage, cancellationToken);
        });

    public static async Task PatchViewAsync(
        SseClient sse,
        IReadOnlyList<ProjectInfo> projects,
        string activeProjectId,
        string signalsJson,
        CancellationToken cancellationToken)
    {
        await DatastarSse.PatchSignalsAsync(sse, signalsJson, cancellationToken: cancellationToken);
        await DatastarSse.PatchElementsAsync(sse, RenderProjectPicker(projects, activeProjectId), cancellationToken: cancellationToken);
        await DatastarSse.PatchElementsAsync(sse, RenderWorkspace(projects, activeProjectId), cancellationToken: cancellationToken);
    }

    public static string RenderProjectPicker(IReadOnlyList<ProjectInfo> projects, string activeProjectId)
    {
        ArgumentNullException.ThrowIfNull(projects);
        var builder = new StringBuilder();
        builder.Append("<div id=\"sidebar-project-picker\" class=\"sidebar-project\">");
        builder.Append("<label class=\"field-label\" for=\"sidebar-project-select\">Project</label>");
        if (projects.Count == 0)
        {
            builder.Append("<span class=\"field-hint\">No projects yet. Create one to get started.</span>");
            builder.Append("</div>");
            return builder.ToString();
        }

        builder.Append("<select id=\"sidebar-project-select\" class=\"select\" data-bind=\"activeProjectId\"");
        builder.Append(" data-on:change=\"@get('/app/_/' + $activeTab + '?projectId=' + $activeProjectId)\">");
        for (var i = 0; i < projects.Count; i++)
        {
            var project = projects[i];
            var selected = project.Id == activeProjectId ? " selected" : string.Empty;
            builder.Append(
                CultureInfo.InvariantCulture,
                $"<option value=\"{WebHtml.Enc(project.Id)}\"{selected}>{WebHtml.Enc(project.Name)}</option>");
        }

        builder.Append("</select></div>");
        return builder.ToString();
    }

    public static string RenderWorkspace(IReadOnlyList<ProjectInfo> projects, string activeProjectId)
    {
        ArgumentNullException.ThrowIfNull(projects);
        var countLabel = projects.Count == 1 ? "1 project" : $"{AppShellTemplate.Count(projects.Count)} projects";
        return $"""
            <main id="workspace-main" class="workspace">
            <header class="workspace-header">
            <div class="stack-sm"><h1 class="workspace-title">Projects</h1><span class="muted">Each project isolates its databases, files, and API keys.</span></div>
            <span class="badge badge-accent">{countLabel}</span>
            </header>
            <div class="workspace-body stack-lg">
            {RenderCreateForm()}
            {RenderProjectGrid(projects, activeProjectId)}
            </div>
            </main>
            """;
    }

    private static string RenderCreateForm() => $"""
        <section class="card stack" data-signals="{WebHtml.Enc("{newProjectName: ''}")}">
        <div class="card-header"><div><h2 class="card-title">Create a project</h2><p class="card-sub">Projects are free to create. The Free plan includes 3.</p></div></div>
        <div class="inline-form">
        <label class="field"><span class="field-label">Project name</span>
        <input class="input mono" type="text" placeholder="my_app" autocomplete="off" spellcheck="false" maxlength="63" data-bind="newProjectName" data-on:keydown="{WebHtml.Enc("evt.key === 'Enter' && @post('/app/_/projects')")}" />
        <span class="field-hint">Lowercase letters, digits, and underscores. Must match <span class="mono">{WebHtml.Enc(NamePattern)}</span></span>
        </label>
        <button type="button" class="btn btn-primary" data-on:click="@post('/app/_/projects')">Create project</button>
        </div>
        </section>
        """;

    private static string RenderProjectGrid(IReadOnlyList<ProjectInfo> projects, string activeProjectId)
    {
        if (projects.Count == 0)
        {
            return """
                <div class="empty-state">
                <h3>No projects yet</h3>
                <p>Create your first project above to provision databases, file buckets, and API keys.</p>
                </div>
                """;
        }

        var builder = new StringBuilder();
        builder.Append("<section class=\"grid-3\">");
        for (var i = 0; i < projects.Count; i++)
        {
            builder.Append(RenderProjectCard(projects[i], projects[i].Id == activeProjectId));
        }

        builder.Append("</section>");
        return builder.ToString();
    }

    private static string RenderProjectCard(ProjectInfo project, bool active)
    {
        var cardStyle = active ? " style=\"border-color: var(--accent)\"" : string.Empty;
        var badge = active
            ? "<span class=\"badge badge-ok\">Active</span>"
            : "<span class=\"badge badge-muted\">Idle</span>";
        var selectButton = active
            ? "<button type=\"button\" class=\"btn btn-secondary btn-sm\" aria-disabled=\"true\">Selected</button>"
            : $"<button type=\"button\" class=\"btn btn-primary btn-sm\" data-on:click=\"{Action("post", $"/app/_/projects/{WebHtml.Url(project.Id)}/select")}\">Select</button>";
        var deleteUrl = $"/app/_/projects/{WebHtml.Url(project.Id)}?projectId=";
        var deleteConfirm = $"Delete project '{project.Name}'? All databases, files, and API keys will be removed.";
        var deleteExpression = WebHtml.Enc(
            $"confirm({WebHtml.JsString(deleteConfirm)}) && @delete({WebHtml.JsString(deleteUrl)} + $activeProjectId)");
        return $"""
            <article class="card stack"{cardStyle}>
            <div class="card-header">
            <div class="stack-sm" style="min-width: 0"><h3 class="card-title truncate">{WebHtml.Enc(project.Name)}</h3><span class="mono muted truncate">{WebHtml.Enc(project.Id)}</span></div>
            {badge}
            </div>
            <p class="card-sub">Created {WebHtml.Enc(WebHtml.FormatDate(project.CreatedAt))}</p>
            <div class="row">
            {JumpButton(project, "databases", "Databases")}
            {JumpButton(project, "explorer", "Explorer")}
            {JumpButton(project, "files", "Files")}
            {JumpButton(project, "keys", "Keys")}
            </div>
            <div class="row-between">
            {selectButton}
            <button type="button" class="btn btn-danger btn-sm" data-on:click="{deleteExpression}">Delete</button>
            </div>
            </article>
            """;
    }

    private static string JumpButton(ProjectInfo project, string tab, string label)
    {
        var url = $"/app/_/{tab}?projectId={WebHtml.Url(project.Id)}";
        var expression = WebHtml.Enc(
            $"$activeProjectId = {WebHtml.JsString(project.Id)}; @get({WebHtml.JsString(url)})");
        return $"<button type=\"button\" class=\"btn btn-ghost btn-sm\" data-on:click=\"{expression}\">{WebHtml.Enc(label)}</button>";
    }

    private static string Action(string verb, string url) => WebHtml.Enc($"@{verb}({WebHtml.JsString(url)})");
}
