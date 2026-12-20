namespace Taiverns.Worker.Plugins;

/// <summary>Which role each of a model's files plays, checked against the roles a plugin knows.</summary>
internal static class FileRoles
{
    /// <summary>
    /// The roles of the model's files. A file of a role the plugin doesn't know, two files of one role, or a model without a
    /// file that <paramref name="reader"/>, which reads one file of each role, needs, can't load.
    /// </summary>
    public static IReadOnlySet<string> Of(ModelFiles model, IReadOnlyList<FileRole> known, string reader)
    {
        var names = known.Select(role => role.Role).ToHashSet();
        if (model.Files.FirstOrDefault(file => !names.Contains(file.Role)) is { } unknown) throw new PluginException($"{model.Id} has a file of the role {unknown.Role}, which the plugin doesn't know: {string.Join(", ", names)}.", "unknownRole");
        var roles = model.Files.Select(file => file.Role).ToHashSet();
        if (roles.Count != model.Files.Count) throw new PluginException($"{model.Id} has two files of one role: {reader} reads one of each.", "unknownRole");
        var missing = known.Where(role => role.Required && !roles.Contains(role.Role)).Select(role => role.Role).ToList();
        if (missing.Count > 0) throw new PluginException($"{model.Id} lacks files {reader} needs: {string.Join(", ", missing)}.", "missingRole");
        return roles;
    }
}
