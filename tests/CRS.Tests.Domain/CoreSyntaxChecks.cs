using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// 语法门禁仅识别显式浮点类型、字面量及转换。实际金额仍由十进制独立基准复核。
internal static class CoreSyntaxChecks
{
    internal static void Validate(string path,SyntaxTree tree,List<string> failures)
    {
        var domain=path.StartsWith("src/Core/CRS.Domain/",StringComparison.Ordinal);
        var business=domain || path.StartsWith("src/Core/CRS.Application/",StringComparison.Ordinal);
        var numerical=path=="src/Core/CRS.Domain/Performance/XirrSolver.cs";
        foreach(var node in tree.GetRoot().DescendantNodes())
        {
            if(!numerical && IsFloating(node) && !NonAmount(path,node))
                Fail(node,"金额计算请使用 decimal，新增浮点用途需单独评审");
            if(!business || node is not UsingDirectiveSyntax directive)continue;
            var name=directive.Name?.ToString().Replace("global::","",StringComparison.Ordinal) ?? "";
            var parts=name.Split('.');
            if(parts.Length>1 && parts[0]=="CRS" &&
                (parts[1] is "Desktop" or "Infrastructure" or "Worker" || domain && parts[1]=="Application"))
                Fail(node,"业务层反向引用 "+name);
        }
        void Fail(SyntaxNode node,string message) =>
            failures.Add($"{path}:{node.GetLocation().GetLineSpan().StartLinePosition.Line+1} {message}");
    }

    private static bool IsFloating(SyntaxNode node) => node switch
    {
        PredefinedTypeSyntax t=>t.Keyword.Kind() is SyntaxKind.FloatKeyword or SyntaxKind.DoubleKeyword,
        LiteralExpressionSyntax literal=>literal.Token.Value is double or float,
        IdentifierNameSyntax id when id.Identifier.ValueText is "Double" or "Single" =>
            id.Parent is not NameColonSyntax && id.Parent?.Parent is not InvocationExpressionSyntax,
        IdentifierNameSyntax id when id.Identifier.ValueText is "ToDouble" or "ToSingle" =>
            id.Parent is MemberAccessExpressionSyntax {Expression: var owner} &&
            owner.ToString() is "Convert" or "System.Convert",
        _=>false
    };

    private static bool NonAmount(string path,SyntaxNode node) =>
        // 曲线采样间隔与 PDF 列坐标不参与金额运算。
        path=="src/Core/CRS.Domain/Performance/PerformanceCurveCalculator.cs" &&
        node.Parent?.ToString()=="dates.Length/160d" ||
        path=="src/Core/CRS.Infrastructure/Brokers/FUTU/Pdf/FutuDividendPdfImporter.cs" &&
        node.Parent is MemberAccessExpressionSyntax m &&
        m.Name.Identifier.ValueText is "PositiveInfinity" or "NegativeInfinity";

    internal static void SelfTest()
    {
        var errors=new List<string>();
        void Inspect(string code)=>Validate("src/Core/CRS.Domain/Probe.cs",CSharpSyntaxTree.ParseText(code),errors);
        Inspect("class Probe { decimal Fee = 0.01m; string Note = \"double\"; }");
        if(errors.Count!=0)throw new Exception("误拒绝十进制金额。");
        foreach(var code in new[]{"using CRS.Infrastructure;", "using X = global::CRS.Application.Test;",
            "class C { double Fee; }","class C { float Cost; }","class C { object Cost = 0.01; }",
            "class C { object Fee = Convert.ToDouble(1); }"})
        {
            errors.Clear();
            Inspect(code);
            if(errors.Count==0)throw new Exception("核心语法反例未拦截："+code);
        }
    }
}
