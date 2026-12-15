namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class DataModelSnippets
{
    public const string Branch = """
        ts branch create tasks_preview --from tasks
        ts branch diff tasks_preview --from tasks
        """;

    public const string BranchDiff = """
        Schema diff  tasks -> tasks_preview
        + field 'tasks.priority'  whole
        + index 'tasks.tasks_priority'  on priority
        2 difference(s). Documents are not compared.
        """;
}
