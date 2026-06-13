using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

var options = CliOptions.Parse(args);
if (options is null)
{
    CliOptions.PrintUsage();
    return 1;
}

var files = FindCSharpFiles(options.Paths).ToArray();
if (files.Length == 0)
{
    Console.Error.WriteLine("No .cs files found.");
    return 1;
}

var changedCount = 0;
var warningCount = 0;

foreach (var file in files)
{
    var result = IdentifierFixer.FixFile(file);
    warningCount += result.Warnings.Count;

    foreach (var warning in result.Warnings)
    {
        Console.Error.WriteLine($"{file}: warning: {warning}");
    }

    if (!result.Changed)
    {
        if (options.Verbose)
        {
            Console.WriteLine($"unchanged {file}");
        }

        continue;
    }

    changedCount++;

    if (options.Check || options.DryRun)
    {
        Console.WriteLine($"would fix {file}");
    }
    else
    {
        File.WriteAllText(file, result.Text, result.Encoding);
        Console.WriteLine($"fixed {file}");
    }
}

if (warningCount > 0)
{
    Console.Error.WriteLine($"{warningCount} warning(s).");
}

if (options.Check && changedCount > 0)
{
    return 2;
}

return 0;

static IEnumerable<string> FindCSharpFiles(IReadOnlyList<string> paths)
{
    foreach (var path in paths)
    {
        if (File.Exists(path))
        {
            if (Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase))
            {
                yield return Path.GetFullPath(path);
            }

            continue;
        }

        if (!Directory.Exists(path))
        {
            Console.Error.WriteLine($"warning: path does not exist: {path}");
            continue;
        }

        foreach (var file in Directory.EnumerateFiles(path, "*.cs", SearchOption.AllDirectories)
                     .Where(static file => !IsIgnoredPath(file)))
        {
            yield return Path.GetFullPath(file);
        }
    }
}

static bool IsIgnoredPath(string path)
{
    var segments = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    return segments.Any(static segment =>
        segment is "bin" or "obj" or ".git" or ".vs");
}

sealed record CliOptions(IReadOnlyList<string> Paths, bool Check, bool DryRun, bool Verbose)
{
    public static CliOptions? Parse(string[] args)
    {
        var paths = new List<string>();
        var check = false;
        var dryRun = false;
        var verbose = false;

        foreach (var arg in args)
        {
            switch (arg)
            {
                case "--check":
                    check = true;
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--verbose":
                    verbose = true;
                    break;
                case "-h" or "--help":
                    return null;
                default:
                    paths.Add(arg);
                    break;
            }
        }

        if (paths.Count == 0)
        {
            return null;
        }

        return new CliOptions(paths, check, dryRun, verbose);
    }

    public static void PrintUsage()
    {
        Console.Error.WriteLine("""
        Usage: CSharpNameFixer [--check] [--dry-run] [--verbose] <file-or-directory>...

        Rewrites C# identifiers to conventional casing using Roslyn syntax parsing.
        Assumes every renamed identifier is only used within the same file.

        Conventions:
          Types, methods, properties, events, enum members, constants: PascalCase
          Interfaces: IPascalCase
          Type parameters: TPascalCase
          Parameters and local variables: camelCase
          Private fields: _camelCase
          Other fields: PascalCase

        Exit codes:
          0  success
          1  invalid input
          2  --check found files that need fixes
        """);
    }
}

static class IdentifierFixer
{
    private static readonly CSharpParseOptions _parseOptions =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    public static FixResult FixFile(string file)
    {
        var source = ReadAllText(file, out var encoding);
        var tree = CSharpSyntaxTree.ParseText(source, _parseOptions, file);
        var root = tree.GetCompilationUnitRoot();

        var collector = new IdentifierCollector();
        collector.Visit(root);

        var map = collector.BuildMap(out var warnings);
        if (map.Count == 0)
        {
            return new FixResult(source, encoding, Changed: false, warnings);
        }

        var rewritten = (CompilationUnitSyntax)new IdentifierRewriter(map).Visit(root)!;
        var text = rewritten.ToFullString();

        return new FixResult(text, encoding, text != source, warnings);
    }

    private static string ReadAllText(string file, out Encoding encoding)
    {
        using var reader = new StreamReader(file, detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        encoding = reader.CurrentEncoding;
        return text;
    }
}

sealed record FixResult(string Text, Encoding Encoding, bool Changed, IReadOnlyList<string> Warnings);

sealed class IdentifierCollector : CSharpSyntaxWalker
{
    private readonly Dictionary<string, HashSet<string>> _candidates = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string> BuildMap(out IReadOnlyList<string> warnings)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var warningList = new List<string>();
        var declaredNames = _candidates.Keys.ToHashSet(StringComparer.Ordinal);

        foreach (var (original, targets) in _candidates.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            targets.Remove(original);
            if (targets.Count == 0)
            {
                continue;
            }

            if (targets.Count > 1)
            {
                warningList.Add($"skipping '{original}' because it has conflicting target names: {string.Join(", ", targets.Order(StringComparer.Ordinal))}");
                continue;
            }

            result[original] = targets.Single();
        }

        foreach (var group in result.GroupBy(static pair => pair.Value, StringComparer.Ordinal)
                     .Where(static group => group.Count() > 1)
                     .ToArray())
        {
            warningList.Add($"skipping target '{group.Key}' because multiple identifiers would rename to it: {string.Join(", ", group.Select(static pair => pair.Key).Order(StringComparer.Ordinal))}");
            foreach (var (original, _) in group)
            {
                result.Remove(original);
            }
        }

        foreach (var (original, target) in result.ToArray())
        {
            if (!declaredNames.Contains(target))
            {
                continue;
            }

            warningList.Add($"skipping '{original}' because target '{target}' already exists in the file");
            result.Remove(original);
        }

        warnings = warningList;
        return result;
    }

    public override void VisitClassDeclaration(ClassDeclarationSyntax node)
    {
        Add(node.Identifier, IdentifierCase.ToPascalCase);
        base.VisitClassDeclaration(node);
    }

    public override void VisitStructDeclaration(StructDeclarationSyntax node)
    {
        Add(node.Identifier, IdentifierCase.ToPascalCase);
        base.VisitStructDeclaration(node);
    }

    public override void VisitRecordDeclaration(RecordDeclarationSyntax node)
    {
        Add(node.Identifier, IdentifierCase.ToPascalCase);
        base.VisitRecordDeclaration(node);
    }

    public override void VisitInterfaceDeclaration(InterfaceDeclarationSyntax node)
    {
        Add(node.Identifier, IdentifierCase.ToInterfaceName);
        base.VisitInterfaceDeclaration(node);
    }

    public override void VisitEnumDeclaration(EnumDeclarationSyntax node)
    {
        Add(node.Identifier, IdentifierCase.ToPascalCase);
        base.VisitEnumDeclaration(node);
    }

    public override void VisitDelegateDeclaration(DelegateDeclarationSyntax node)
    {
        Add(node.Identifier, IdentifierCase.ToPascalCase);
        base.VisitDelegateDeclaration(node);
    }

    public override void VisitMethodDeclaration(MethodDeclarationSyntax node)
    {
        Add(node.Identifier, IdentifierCase.ToPascalCase);
        base.VisitMethodDeclaration(node);
    }

    public override void VisitPropertyDeclaration(PropertyDeclarationSyntax node)
    {
        Add(node.Identifier, IdentifierCase.ToPascalCase);
        base.VisitPropertyDeclaration(node);
    }

    public override void VisitEventDeclaration(EventDeclarationSyntax node)
    {
        Add(node.Identifier, IdentifierCase.ToPascalCase);
        base.VisitEventDeclaration(node);
    }

    public override void VisitEnumMemberDeclaration(EnumMemberDeclarationSyntax node)
    {
        Add(node.Identifier, IdentifierCase.ToPascalCase);
        base.VisitEnumMemberDeclaration(node);
    }

    public override void VisitFieldDeclaration(FieldDeclarationSyntax node)
    {
        foreach (var variable in node.Declaration.Variables)
        {
            var target = node.Modifiers.Any(SyntaxKind.ConstKeyword)
                ? IdentifierCase.ToPascalCase(variable.Identifier.ValueText)
                : IsPrivateField(node)
                    ? IdentifierCase.ToPrivateFieldName(variable.Identifier.ValueText)
                    : IdentifierCase.ToPascalCase(variable.Identifier.ValueText);

            Add(variable.Identifier, target);
        }

        base.VisitFieldDeclaration(node);
    }

    public override void VisitEventFieldDeclaration(EventFieldDeclarationSyntax node)
    {
        foreach (var variable in node.Declaration.Variables)
        {
            Add(variable.Identifier, IdentifierCase.ToPascalCase);
        }

        base.VisitEventFieldDeclaration(node);
    }

    public override void VisitLocalDeclarationStatement(LocalDeclarationStatementSyntax node)
    {
        foreach (var variable in node.Declaration.Variables)
        {
            var target = node.Modifiers.Any(SyntaxKind.ConstKeyword)
                ? IdentifierCase.ToPascalCase(variable.Identifier.ValueText)
                : IdentifierCase.ToCamelCase(variable.Identifier.ValueText);

            Add(variable.Identifier, target);
        }

        base.VisitLocalDeclarationStatement(node);
    }

    public override void VisitForStatement(ForStatementSyntax node)
    {
        if (node.Declaration is not null)
        {
            foreach (var variable in node.Declaration.Variables)
            {
                Add(variable.Identifier, IdentifierCase.ToCamelCase);
            }
        }

        base.VisitForStatement(node);
    }

    public override void VisitForEachStatement(ForEachStatementSyntax node)
    {
        Add(node.Identifier, IdentifierCase.ToCamelCase);
        base.VisitForEachStatement(node);
    }

    public override void VisitCatchDeclaration(CatchDeclarationSyntax node)
    {
        Add(node.Identifier, IdentifierCase.ToCamelCase);
        base.VisitCatchDeclaration(node);
    }

    public override void VisitParameter(ParameterSyntax node)
    {
        Add(node.Identifier, IsRecordPrimaryConstructorParameter(node)
            ? IdentifierCase.ToPascalCase
            : IdentifierCase.ToCamelCase);
        base.VisitParameter(node);
    }

    public override void VisitTypeParameter(TypeParameterSyntax node)
    {
        Add(node.Identifier, IdentifierCase.ToTypeParameterName);
        base.VisitTypeParameter(node);
    }

    public override void VisitSingleVariableDesignation(SingleVariableDesignationSyntax node)
    {
        Add(node.Identifier, IdentifierCase.ToCamelCase);
        base.VisitSingleVariableDesignation(node);
    }

    private void Add(SyntaxToken token, Func<string, string> transform) => Add(token, transform(token.ValueText));

    private static bool IsPrivateField(FieldDeclarationSyntax node) =>
        !node.Modifiers.Any(SyntaxKind.PublicKeyword) &&
        !node.Modifiers.Any(SyntaxKind.ProtectedKeyword) &&
        !node.Modifiers.Any(SyntaxKind.InternalKeyword);

    private static bool IsRecordPrimaryConstructorParameter(ParameterSyntax node) =>
        node.Parent is ParameterListSyntax { Parent: RecordDeclarationSyntax };

    private void Add(SyntaxToken token, string target)
    {
        var original = token.ValueText;
        if (string.IsNullOrWhiteSpace(original) || original == "_" || string.IsNullOrWhiteSpace(target))
        {
            return;
        }

        if (!_candidates.TryGetValue(original, out var targets))
        {
            targets = new HashSet<string>(StringComparer.Ordinal);
            _candidates[original] = targets;
        }

        targets.Add(target);
    }
}

sealed class IdentifierRewriter(IReadOnlyDictionary<string, string> map) : CSharpSyntaxRewriter
{
    public override SyntaxToken VisitToken(SyntaxToken token)
    {
        if (!token.IsKind(SyntaxKind.IdentifierToken) ||
            IsInUsingDirective(token) ||
            !map.TryGetValue(token.ValueText, out var target))
        {
            return base.VisitToken(token);
        }

        return SyntaxFactory.Identifier(token.LeadingTrivia, target, token.TrailingTrivia);
    }

    private static bool IsInUsingDirective(SyntaxToken token) =>
        token.Parent?.AncestorsAndSelf().OfType<UsingDirectiveSyntax>().Any() == true;
}

static partial class IdentifierCase
{
    public static string ToPascalCase(string identifier)
    {
        var words = SplitWords(identifier).ToArray();
        if (words.Length == 0)
        {
            return identifier;
        }

        return string.Concat(words.Select(ToTitleWord));
    }

    public static string ToCamelCase(string identifier)
    {
        var pascal = ToPascalCase(identifier);
        if (pascal.Length == 0)
        {
            return identifier;
        }

        return char.ToLowerInvariant(pascal[0]) + pascal[1..];
    }

    public static string ToPrivateFieldName(string identifier) => "_" + ToCamelCase(identifier);

    public static string ToInterfaceName(string identifier)
    {
        var pascal = ToPascalCase(identifier);
        return pascal.StartsWith('I') && pascal.Length > 1 && char.IsUpper(pascal[1])
            ? pascal
            : "I" + pascal.TrimStart('I');
    }

    public static string ToTypeParameterName(string identifier)
    {
        var trimmed = identifier.TrimStart('@').Trim('_');
        if (trimmed == "T")
        {
            return "T";
        }

        var withoutPrefix = trimmed.Length > 1 && trimmed[0] is 'T' or 't'
            ? trimmed[1..].TrimStart('_')
            : trimmed;

        return "T" + ToPascalCase(withoutPrefix);
    }

    private static string ToTitleWord(string word)
    {
        if (word.Length == 0)
        {
            return word;
        }

        var lower = word.ToLowerInvariant();
        return char.ToUpperInvariant(lower[0]) + lower[1..];
    }

    private static IEnumerable<string> SplitWords(string identifier)
    {
        var trimmed = identifier.TrimStart('@').Trim('_');
        foreach (Match match in WordRegex().Matches(trimmed))
        {
            yield return match.Value;
        }
    }

    [GeneratedRegex(@"[A-Z]+(?=[A-Z][a-z]|\b)|[A-Z]?[a-z]+|[0-9]+|[A-Z]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordRegex();
}
