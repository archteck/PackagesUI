using PackagesUI.Models;

namespace PackagesUI.ViewModels;

/// <summary>An entry of the project list; the first one ("All projects") has no project.</summary>
public sealed class ProjectItemViewModel : ViewModelBase
{
    public ProjectItemViewModel(ProjectInfo? project, string? root, int totalPackages = 0)
    {
        Project = project;
        if (project is null)
        {
            Title = "All projects";
            Subtitle = totalPackages == 1 ? "1 package" : $"{totalPackages} packages";
            return;
        }

        Title = project.Name;
        var relative = root is null ? project.ProjectPath : Path.GetRelativePath(root, Path.GetDirectoryName(project.ProjectPath)!);
        var count = project.Packages.Count;
        var parts = new List<string> { count == 1 ? "1 package" : $"{count} packages" };
        if (project.CentralManagement)
        {
            parts.Add("central versions");
        }

        if (project.Problem is not null)
        {
            parts.Add("can't be read");
        }

        Subtitle = relative == "." ? string.Join(" · ", parts) : $"{relative} · {string.Join(" · ", parts)}";
        Tip = project.Problem ?? project.ProjectPath;
    }

    public ProjectInfo? Project { get; }

    public string Title { get; }

    public string Subtitle { get; }

    public string? Tip { get; }
}
