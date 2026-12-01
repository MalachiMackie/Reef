using System.Text;
using Reef.Core.TypeChecking;

namespace Reef.Core.Expressions;

public interface IExpression
{
    ExpressionType ExpressionType { get; }

    TypeChecker.ITypeReference? ResolvedType { get; set; }

    SourceRange SourceRange { get; }
    bool Diverges { get; }
    bool ValueUseful { get; set; }
}

public record ExpressionValue(IExpression Value)
{
    public TypeChecker.ITypeReference? ValueType => Value.ResolvedType;
    public bool Diverges => Value.Diverges;
    public bool ValueUseful => Value.ValueUseful;
    public SourceRange SourceRange => Value.SourceRange;
    public ExpressionType ExpressionType => Value.ExpressionType;
    public TypeChecker.ITypeReference? DestinationType { get; set; }
}

// Only used during parsing, should not exist turing type checking phase
public record TypeIdentifierExpression(ITypeIdentifier TypeIdentifier) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.TypeIdentifier;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }

    public SourceRange SourceRange => TypeIdentifier.SourceRange;

    public bool Diverges => false;
    public bool ValueUseful { get; set; }
}

public record ValueAccessorExpression(ValueAccessor ValueAccessor) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.ValueAccess;

    public TypeChecker.ITypeReference? ResolvedType { get; set; }

    public SourceRange SourceRange => new(ValueAccessor.Token.SourceSpan, ValueAccessor.Token.SourceSpan);

    public TypeChecker.IVariable? ReferencedVariable { get; set; }

    public bool Diverges => false;
    public bool ValueUseful { get; set; }
    public TypeChecker.InstantiatedFunction? FunctionInstantiation { get; set; }

    public override string ToString()
    {
        return ValueAccessor.ToString();
    }
}

public record MemberAccessExpression(MemberAccess MemberAccess) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.MemberAccess;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }
    public SourceRange SourceRange => MemberAccess.Owner.SourceRange with { End = MemberAccess.MemberName?.SourceSpan ?? MemberAccess.Owner.SourceRange.End };
    public bool Diverges { get; } = MemberAccess.Owner.Diverges;
    public bool ValueUseful { get; set; }

    public override string ToString()
    {
        return MemberAccess.ToString();
    }
}

public record StaticMemberAccessExpression(StaticMemberAccess StaticMemberAccess) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.StaticMemberAccess;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }
    public TypeChecker.ITypeReference? OwnerType { get; set; }

    public SourceRange SourceRange => StaticMemberAccess.Type.SourceRange with
    {
        End = StaticMemberAccess.MemberName?.SourceSpan ?? StaticMemberAccess.Type.SourceRange.End
    };

    public bool Diverges => false;
    public bool ValueUseful { get; set; }

    public override string ToString()
    {
        return StaticMemberAccess.ToString();
    }
}

public record MemberAccess(ExpressionValue Owner, StringToken? MemberName, IReadOnlyList<ITypeIdentifier>? TypeArguments)
{
    public override string ToString()
    {
        return $"{Owner}.{MemberName}";
    }

    public MemberType? MemberType { get; set; }
    public TypeChecker.ITypeReference? OwnerType { get; set; }
    public TypeChecker.InstantiatedFunction? InstantiatedFunction { get; set; }
}

public record StaticMemberAccess(ITypeIdentifier Type, StringToken? MemberName, IReadOnlyList<ITypeIdentifier>? TypeArguments)
{
    public MemberType? MemberType { get; set; }
    public TypeChecker.InstantiatedFunction? InstantiatedFunction { get; set; }

    public override string ToString()
    {
        return $"{Type}::{MemberName}";
    }
}

public enum MemberType
{
    Field,
    Function,
    Variant
}

public record UnaryOperatorExpression(UnaryOperator UnaryOperator) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.UnaryOperator;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }
    public bool Diverges { get; } = UnaryOperator.Operand?.Diverges ?? false;
    public bool ValueUseful { get; set; }

    public SourceRange SourceRange
    {
        get
        {
            if (UnaryOperator.OperatorType.IsPrefix())
            {
                return new SourceRange(
                    UnaryOperator.OperatorToken.SourceSpan,
                    UnaryOperator.Operand?.SourceRange.End ?? UnaryOperator.OperatorToken.SourceSpan);
            }

            return new SourceRange(
                UnaryOperator.Operand?.SourceRange.Start ?? UnaryOperator.OperatorToken.SourceSpan,
                UnaryOperator.OperatorToken.SourceSpan);
        }
    }

    public override string ToString()
    {
        return UnaryOperator.ToString();
    }
}

public record BinaryOperatorExpression(BinaryOperator BinaryOperator) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.BinaryOperator;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }

    public SourceRange SourceRange
    {
        get
        {
            var start = BinaryOperator.Left?.SourceRange.Start ?? BinaryOperator.OperatorToken.SourceSpan;
            var end = BinaryOperator.Right?.SourceRange.End ?? BinaryOperator.OperatorToken.SourceSpan;

            return new SourceRange(start, end);
        }
    }

    public bool Diverges { get; } = (BinaryOperator.Left?.Diverges ?? false) || (BinaryOperator.Right?.Diverges ?? false);
    public bool ValueUseful { get; set; }

    public override string ToString()
    {
        return BinaryOperator.ToString();
    }
}

public record WhileExpression(ExpressionValue? Check, ExpressionValue? Body, SourceRange SourceRange) : IExpression
{
    public TypeChecker.ITypeReference? ResolvedType { get; set; }
    public ExpressionType ExpressionType => ExpressionType.While;

    public bool Diverges => Check is { Diverges: true } || Body is { Diverges: true };

    public bool ValueUseful { get; set; }

    public override string ToString()
    {
        return $"while ({Check}) {Body}";
    }
}

public record BreakExpression(SourceRange SourceRange) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.Break;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }
    public bool Diverges => false;
    public bool ValueUseful { get; set; }

    public override string ToString()
    {
        return "break";
    }
}

public record ContinueExpression(SourceRange SourceRange) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.Continue;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }
    public bool Diverges => false;
    public bool ValueUseful { get; set; }

    public override string ToString()
    {
        return "continue";
    }
}

public record FillCollectionExpression(
    ExpressionValue Element,
    IntToken LengthSpecifier,
    Token? BoxingSpecifier,
    SourceRange SourceRange) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.FillCollection;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }
    public bool Diverges => Element.Diverges;
    public bool ValueUseful { get; set; }

    public override string ToString()
    {
        var sb = new StringBuilder("[");
        if (BoxingSpecifier is not null)
        {
            sb.Append(BoxingSpecifier);
            sb.Append("; ");
        }

        sb.Append($"{Element}; {LengthSpecifier}]");
        return sb.ToString();
    }
}

public record CollectionExpression(
    IReadOnlyList<ExpressionValue> Elements, Token? BoxingSpecifier, SourceRange SourceRange) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.Collection;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }
    public bool Diverges => Elements.Any(x => x.Diverges);
    public bool ValueUseful { get; set; }

    public override string ToString()
    {
        var sb = new StringBuilder("[");
        if (BoxingSpecifier is not null)
        {
            sb.Append(BoxingSpecifier);
            sb.Append("; ");
        }

        sb.AppendJoin(", ", Elements);
        sb.Append(']');

        return sb.ToString();
    }
}

public record IndexExpression(
    ExpressionValue Collection,
    ExpressionValue? Index,
    SourceRange SourceRange) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.Index;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }

    public bool Diverges { get; } = Collection.Diverges || Index is { Diverges: true };
    public bool ValueUseful { get; set; }

    public override string ToString()
    {
        return $"{Collection}[{Index?.ToString() ?? "??"}]";
    }
}

public record VariableDeclarationExpression(VariableDeclaration VariableDeclaration, SourceRange SourceRange)
    : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.VariableDeclaration;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }

    public bool Diverges { get; } = VariableDeclaration.Value?.Diverges ?? false;
    public bool ValueUseful { get; set; }

    public override string ToString()
    {
        return VariableDeclaration.ToString();
    }
}

// todo: better name
public record IfExpressionExpression(IfExpression IfExpression, SourceRange SourceRange) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.IfExpression;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }

    // If expression only diverges if all branches diverge
    public bool Diverges { get; } =
        IfExpression is { Body.Diverges: true, ElseBody.Diverges: true }
        && IfExpression.ElseIfs.All(x => x.Body is { Diverges: true });

    public bool ValueUseful
    {
        get;
        set
        {
            field = value;
            IfExpression.Body?.Value.ValueUseful = value;
            foreach (var elseIf in IfExpression.ElseIfs)
            {
                elseIf.Body?.Value.ValueUseful = value;
            }
            IfExpression.ElseBody?.Value.ValueUseful = value;
        }
    }

    public override string ToString()
    {
        return IfExpression.ToString();
    }
}

public record AttributeReference(DefId AttributeId);

public record ForExpression(
    ExpressionValue? InitializerExpression,
    ExpressionValue? CheckExpression,
    ExpressionValue? IncrementExpression,
    ExpressionValue? Body,
    SourceRange SourceRange) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.For;

    public TypeChecker.ITypeReference? ResolvedType { get; set; }

    public bool Diverges => new[] { InitializerExpression, CheckExpression, IncrementExpression, Body }.Any(x => x is { Diverges: true });

    public bool ValueUseful
    {
        get;
        set
        {
            field = value;
            Body?.Value.ValueUseful = value;
        }
    }

    public override string ToString()
    {
        var sb = new StringBuilder("for (");
        if (InitializerExpression is not null)
        {
            sb.Append(InitializerExpression.ToString());
        }
        sb.Append(';');
        if (CheckExpression is not null)
        {
            sb.Append(' ');
            sb.Append(CheckExpression.ToString());
        }
        sb.Append(';');
        if (IncrementExpression is not null)
        {
            sb.Append(' ');
            sb.Append(IncrementExpression.ToString());
        }
        sb.Append(')');
        if (Body is not null)
        {
            sb.Append(Body.ToString());
        }

        return sb.ToString();
    }

}

public record BlockExpression(Block Block, SourceRange SourceRange) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.Block;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }

    public bool Diverges { get; } = Block.Expressions.Any(x => x.Diverges);
    private bool _valueUseful;
    public bool ValueUseful
    {
        get => _valueUseful;
        set
        {
            _valueUseful = value;
            if (Block.Expressions.Count > 0)
            {
                Block.Expressions[^1].Value.ValueUseful = value;
            }
        }
    }

    public override string ToString()
    {
        return Block.ToString();
    }
}

public record TupleExpression(IReadOnlyList<ExpressionValue> Values, SourceRange SourceRange) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.Tuple;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }
    public bool Diverges { get; } = Values.Any(x => x.Diverges);
    public bool ValueUseful { get; set; }
}

public record MethodCallExpression(MethodCall MethodCall, SourceRange SourceRange) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.MethodCall;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }
    public bool Diverges { get; } = MethodCall.Method.Diverges;
    public bool ValueUseful { get; set; }

    public override string ToString()
    {
        return MethodCall.ToString();
    }
}

public record MethodReturnExpression(MethodReturn MethodReturn, SourceRange SourceRange) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.MethodReturn;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }
    public bool Diverges => true;
    public bool ValueUseful { get; set; }

    public override string ToString()
    {
        return MethodReturn.ToString();
    }
}

public record UnionClassVariantInitializerExpression(
    UnionClassVariantInitializer UnionInitializer,
    SourceRange SourceRange) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.UnionClassVariantInitializer;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }
    public bool Diverges { get; } = UnionInitializer.FieldInitializers.Any(x => x.Value is { Diverges: true });
    public bool ValueUseful { get; set; }
}

public record MatchesExpression(ExpressionValue ValueExpression, IPattern? Pattern, SourceRange SourceRange) : IExpression
{
    /// <summary>
    ///     Collection of declared variables within <see cref="Pattern" />. Initialized during type checking
    /// </summary>
    public IReadOnlyList<TypeChecker.LocalVariable> DeclaredVariables { get; set; } = [];

    public ExpressionType ExpressionType => ExpressionType.Matches;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }

    public bool Diverges { get; } = ValueExpression.Diverges;
    public bool ValueUseful { get; set; }

    public override string ToString()
    {
        var sb = new StringBuilder($"{ValueExpression} matches");
        if (Pattern is not null)
        {
            sb.Append($" {Pattern}");
        }

        return sb.ToString();
    }
}

public record UnionClassVariantInitializer(
    NamedTypeIdentifier UnionType,
    StringToken VariantIdentifier,
    IReadOnlyList<FieldInitializer> FieldInitializers)
{
    public override string ToString()
    {
        return $"{UnionType}::{VariantIdentifier} {{\r\n\t{string.Join("\r\n\t,", FieldInitializers)}\r\n}}";
    }

    public uint? VariantIndex { get; set; }
}

public record GrabExpression(ExpressionValue? Value, SourceRange SourceRange) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.Grab;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }
    public bool Diverges { get; } = Value is { Diverges: true };
    public bool ValueUseful { get; set; }

    public override string ToString()
    {
        return $"grab {Value}";
    }
}

public record ObjectInitializerExpression(ObjectInitializer ObjectInitializer, SourceRange SourceRange) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.ObjectInitializer;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }
    public bool Diverges { get; } = ObjectInitializer.FieldInitializers.Any(x => x.Value is { Diverges: true });
    public bool ValueUseful { get; set; }

    public override string ToString()
    {
        return ObjectInitializer.ToString();
    }
}

public record VariableDeclaration(
    StringToken VariableNameToken,
    MutabilityModifier? MutabilityModifier,
    ITypeIdentifier? Type,
    ExpressionValue? Value)
{
    public TypeChecker.IVariable? Variable { get; set; }

    public override string ToString()
    {
        var sb = new StringBuilder("var ");
        if (MutabilityModifier is not null)
        {
            sb.Append($"{MutabilityModifier} ");
        }

        sb.Append($"{VariableNameToken}");
        if (Type is not null)
        {
            sb.Append($": {Type} ");
        }

        if (Value is not null)
        {
            sb.Append($" = {Value}");
        }

        return sb.ToString();
    }
}

public record MutabilityModifier(Token Modifier)
{
    public override string ToString()
    {
        return Modifier.ToString();
    }
}

public record MatchExpression(ExpressionValue Value, IReadOnlyList<MatchArm> Arms, SourceRange SourceRange) : IExpression
{
    public ExpressionType ExpressionType => ExpressionType.Match;
    public TypeChecker.ITypeReference? ResolvedType { get; set; }
    public bool Diverges { get; } = Value.Diverges || Arms.All(x => x.Expression is { Diverges: true });
    public bool ValueUseful { get; set; }
}

public record MatchArm(IPattern Pattern, ExpressionValue? Expression);

public record IfExpression(
    ExpressionValue CheckExpression,
    ExpressionValue? Body,
    IReadOnlyCollection<ElseIf> ElseIfs,
    ExpressionValue? ElseBody)
{
    public override string ToString()
    {
        var sb = new StringBuilder($"if({CheckExpression}) {Body}");
        foreach (var elseIf in ElseIfs)
        {
            sb.Append($" {elseIf}");
        }

        if (ElseBody is not null)
        {
            sb.Append($" else {ElseBody}");
        }

        return sb.ToString();
    }
}

public record Block(IReadOnlyList<ExpressionValue> Expressions, IReadOnlyList<LangFunction> Functions, IReadOnlyList<ModuleImport> ScopedImports)
{
    public bool HasTailExpression => false;

    public override string ToString()
    {
        var sb = new StringBuilder("{\n");
        foreach (var expression in Expressions)
        {
            sb.Append($"{expression};\n");
        }

        foreach (var function in Functions)
        {
            sb.Append($"{function}\n");
        }

        sb.Append('}');

        return sb.ToString();
    }
}

public record ValueAccessor(ValueAccessType AccessType, Token Token, IReadOnlyList<ITypeIdentifier>? TypeArguments, IReadOnlyList<StringToken> ModulePath, bool ModulePathIsGlobal)
{
    public override string ToString()
    {
        var sb = new StringBuilder();
        if (ModulePathIsGlobal)
        {
            sb.Append(":::");
        }
        foreach (var moduleSegment in ModulePath)
        {
            sb.Append(moduleSegment);
            sb.Append(":::");
        }
        return Token.ToString();
    }
}

public record UnaryOperator(UnaryOperatorType OperatorType, ExpressionValue? Operand, Token OperatorToken)
{
    public override string ToString()
    {
        // todo: prefix and postfix
        return $"|{Operand}{OperatorToken}|";
    }
}

public static class UnaryOperatorTypeExtensions
{
    public static bool IsPrefix(this UnaryOperatorType @operator)
    {
        return @operator is UnaryOperatorType.Not or UnaryOperatorType.Negate;
    }
}

public record BinaryOperator(
    BinaryOperatorType OperatorType,
    ExpressionValue? Left,
    ExpressionValue? Right,
    Token OperatorToken)
{
    public override string ToString()
    {
        return $"|{Left} {OperatorToken} {Right}|";
    }
}

public record ElseIf(ExpressionValue CheckExpression, ExpressionValue? Body)
{
    public override string ToString()
    {
        return $"else if ({CheckExpression}) {Body}";
    }
}

public record MethodCall(ExpressionValue Method, IReadOnlyList<ExpressionValue> ArgumentList)
{
    public override string ToString()
    {
        return $"{Method}({string.Join(", ", ArgumentList)})";
    }
}

public record MethodReturn(ExpressionValue? Expression)
{
    public override string ToString()
    {
        return Expression is null
            ? "return"
            : $"return {Expression}";
    }
}

public record ObjectInitializer(NamedTypeIdentifier Type, IReadOnlyList<FieldInitializer> FieldInitializers)
{
    public override string ToString()
    {
        var sb = new StringBuilder($"new {Type} {{\n");

        foreach (var fieldInitializer in FieldInitializers)
        {
            sb.AppendLine($"{fieldInitializer.FieldName} = {fieldInitializer.Value},");
        }

        sb.Append('}');

        return sb.ToString();
    }
}

public record FieldInitializer(StringToken FieldName, ExpressionValue? Value)
{
    public TypeChecker.TypeField? TypeField { get; set; }
}

public enum BinaryOperatorType
{
    LessThan,
    LessThanOrEqual,
    GreaterThan,
    GreaterThanOrEqual,
    Plus,
    Minus,
    Multiply,
    Divide,
    EqualityCheck,
    NegativeEqualityCheck,
    ValueAssignment,
    BooleanAnd,
    BooleanOr,
    Modulo
}

public enum ValueAccessType
{
    Variable,
    Literal
}

public enum UnaryOperatorType
{
    FallOut,
    Not,
    Negate,
    Increment,
    Decrement,
}

public enum ExpressionType
{
    None,
    Grab,
    ValueAccess,
    For,
    UnaryOperator,
    BinaryOperator,
    VariableDeclaration,
    IfExpression,
    Block,
    MethodCall,
    MethodReturn,
    ObjectInitializer,
    MemberAccess,
    StaticMemberAccess,
    UnionClassVariantInitializer,
    Matches,
    Match,
    Tuple,
    While,
    Break,
    Continue,
    TypeIdentifier,
    Negate,
    Collection,
    FillCollection,
    Index
}
