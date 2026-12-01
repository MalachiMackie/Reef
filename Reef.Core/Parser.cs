using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Reef.Core.Expressions;

namespace Reef.Core;

public sealed class Parser : IDisposable
{
    private readonly List<ParserError> _errors = [];
    private IEnumerator<Token> _tokens;
    private readonly ModuleId _moduleId;
    private bool _hasNext;

    private Parser(ModuleId moduleId, IEnumerable<Token> tokens)
    {
        _tokens = tokens.GetEnumerator();
        _moduleId = moduleId;
    }

    private Token Current => _hasNext ? _tokens.Current : throw new InvalidOperationException("No current token");
    private Token? _lastToken;

    public void Dispose()
    {
        _tokens.Dispose();
    }

    public static ParseResult Parse(ModuleId moduleId, IEnumerable<Token> tokens)
    {
        using var parser = new Parser(moduleId, tokens);

        return parser.ParseInner();
    }

    /// <summary>
    ///     static entry point for a single expression. Used for testing
    /// </summary>
    /// <returns></returns>
    public static IExpression? PopExpression(ModuleId moduleId, IEnumerable<Token> tokens)
    {
        using var parser = new Parser(moduleId, tokens);

        if (!parser.MoveNext())
        {
            return null;
        }

        return parser.PopExpression();
    }

    private void PrependTokens(IReadOnlyList<Token> newValues)
    {
        if (newValues.Count == 0)
        {
            return;
        }

        IEnumerable<Token> newTokens = newValues;
        if (_hasNext)
        {
            newTokens = newTokens.Append(Current);
        }
        newTokens = newTokens.Concat(Enumerate(_tokens));

        _tokens = newTokens.GetEnumerator();
        _hasNext = _tokens.MoveNext();
        _lastToken = _tokens.Current;
    }

    private static IEnumerable<T> Enumerate<T>(IEnumerator<T> values)
    {
        while (values.MoveNext())
            yield return values.Current;
    }

    private bool MoveNext()
    {
        if (!_tokens.MoveNext())
        {
            _hasNext = false;
            return false;
        }

        var hasNext = true;

        while (hasNext && _tokens.Current.Type is TokenType.MultiLineComment or TokenType.SingleLineComment)
        {
            // drop the comment and try again
            hasNext = _tokens.MoveNext();
        }

        _hasNext = hasNext;
        if (_hasNext)
        {
            _lastToken = _tokens.Current;
        }

        return hasNext;
    }

    private ParseResult ParseInner()
    {
        if (!MoveNext())
        {
            return new ParseResult(new LangModule(_moduleId, [], [], [], [], [], []), []);
        }

        var scope = GetScope(
            null,
            [
                Scope.ScopeType.TypeDefinition,
                Scope.ScopeType.Expression,
                Scope.ScopeType.Function,
                Scope.ScopeType.ModuleImport,
                Scope.ScopeType.AttributeDefinition
            ]);

        return new ParseResult(
            new LangModule(
                _moduleId,
                scope.Expressions,
                scope.Functions,
                scope.Classes,
                scope.Unions,
                scope.ModuleImports,
                scope.AttributeDefinitions),
            _errors
        );
    }

    private Scope GetMemberList(
        HashSet<MemberType> allowedMemberTypes)
    {
        const TokenType closingToken = TokenType.RightBrace;
        var allowVariant = allowedMemberTypes.Contains(MemberType.UnionVariant);

        List<TokenType> expectedTokensList = [closingToken];
        foreach (var type in allowedMemberTypes)
        {
            expectedTokensList.AddRange(type switch
            {
                MemberType.Function => [TokenType.Fn, TokenType.Pub, TokenType.Static],
                MemberType.Field => [TokenType.Field, TokenType.Pub, TokenType.Mut, TokenType.Static],
                MemberType.UnionVariant => [TokenType.Identifier],
                _ => throw new ArgumentOutOfRangeException()
            });
        }

        var expectedTokens = expectedTokensList.Distinct().ToArray();

        var start = Current.SourceSpan;
        if (!MoveNext())
        {
            LogError(null, allowComma: false);

            return new Scope
            {
                Classes = [],
                Expressions = [],
                Fields = [],
                Functions = [],
                Unions = [],
                Variants = [],
                AttributeDefinitions = [],
                ModuleImports = [],
                SourceRange = new SourceRange(start, start)
            };
        }

        Token? foundClosingToken = null;

        var functions = new List<LangFunction>();
        var fields = new List<ClassField>();
        var variants = new List<IProgramUnionVariant>();

        var expectComma = false;

        while (_hasNext)
        {
            if (Current.Type == TokenType.Comma)
            {
                if (!MoveNext())
                {
                    break;
                }

                expectComma = false;
            }
            else if (Current.Type == closingToken)
            {
                foundClosingToken = Current;
                MoveNext();
                break;
            }
            else if (expectComma)
            {
                _errors.Add(ParserError.ExpectedToken(Current, TokenType.Comma, closingToken));
            }

            if (Current.Type == closingToken)
            {
                foundClosingToken = Current;
                MoveNext();
                break;
            }

            if (!IsMember(Current.Type, allowVariant))
            {
                LogError(Current, allowComma: false);
                if (!MoveNext())
                {
                    LogError(null, allowComma: false);
                    break;
                }

                continue;
            }

            var (function, field, variant) = GetMember(allowedMemberTypes);
            if (function is not null)
            {
                functions.Add(function);
            }
            else if (field is not null)
            {
                fields.Add(field);
                expectComma = true;
            }
            else if (variant is not null)
            {
                variants.Add(variant);
                expectComma = true;
            }

            if (!_hasNext)
            {
                LogError(null, allowComma: true);
                break;
            }
        }

        var endToken = foundClosingToken ?? _lastToken.NotNull();

        return new Scope
        {
            Classes = [],
            Expressions = [],
            Functions = functions,
            Fields = fields,
            Unions = [],
            Variants = variants,
            AttributeDefinitions = [],
            ModuleImports = [],
            SourceRange = new SourceRange(start, endToken.SourceSpan)
        };

        void LogError(Token? foundToken, bool allowComma) => _errors.Add(ParserError.ExpectedToken(foundToken, allowComma ? [.. expectedTokens, TokenType.Comma] : expectedTokens));
    }

    /// <summary>
    ///     Get a scope. Expects first token to be the token that opened the scope, or the first token in the scope when no
    ///     token opened the scope
    /// </summary>
    /// <returns></returns>
    /// <exception cref="InvalidOperationException"></exception>
    private Scope GetScope(
        TokenType? closingToken,
        HashSet<Scope.ScopeType> allowedScopeTypes)
    {
        if (allowedScopeTypes.Count == 0)
        {
            throw new InvalidOperationException("Expected at least one allowed scope type");
        }
        List<TokenType> expectedTokensList = [];
        foreach (var type in allowedScopeTypes)
        {
            expectedTokensList.AddRange(type switch
            {
                Scope.ScopeType.Function => [TokenType.Fn, TokenType.Pub, TokenType.Static, TokenType.Extern],
                Scope.ScopeType.TypeDefinition => [TokenType.Class, TokenType.Union, TokenType.Pub, TokenType.Unboxed, TokenType.Boxed, TokenType.Extern],
                Scope.ScopeType.Expression => [],
                Scope.ScopeType.ModuleImport => [TokenType.Use],
                Scope.ScopeType.AttributeDefinition => [TokenType.Attribute],
                _ => throw new ArgumentOutOfRangeException(type.ToString())
            });
        }

        if (closingToken.HasValue)
        {
            expectedTokensList.Add(closingToken.Value);
        }

        var expectedTokens = expectedTokensList.Distinct().ToArray();

        Action<Token?> logError = allowedScopeTypes.Contains(Scope.ScopeType.Expression)
            ? foundToken => _errors.Add(ParserError.ExpectedTokenOrExpression(foundToken, expectedTokens))
            : foundToken => _errors.Add(ParserError.ExpectedToken(foundToken, expectedTokens));

        var start = Current.SourceSpan;
        // if there's a closing token, then we're expecting
        if (closingToken.HasValue && !MoveNext())
        {
            logError(null);

            return new Scope
            {
                Classes = [],
                Expressions = [],
                Fields = [],
                Functions = [],
                Unions = [],
                Variants = [],
                ModuleImports = [],
                AttributeDefinitions = [],
                SourceRange = new SourceRange(start, start)
            };
        }

        Token? foundClosingToken = null;

        var expressions = new List<IExpression>();
        var functions = new List<LangFunction>();
        var fields = new List<ClassField>();
        var classes = new List<ProgramClass>();
        var unions = new List<ProgramUnion>();
        var variants = new List<IProgramUnionVariant>();
        var attributeDefinitions = new List<AttributeDefinition>();
        var moduleImports = new List<ModuleImport>();

        while (_hasNext)
        {
            if (Current.Type == closingToken)
            {
                foundClosingToken = Current;
                MoveNext();
                break;
            }

            var attributes = GetAttributes();

            var (accessModifier, mutabilityModifier, staticModifier, externModifier, boxingModifier) = GetModifiers();

            if (!_hasNext)
            {
                // todo: this produces wacky error messages that don't actually line up with what is expected

                var expectedTokensWithoutModifiers = expectedTokens.Except(
                    new[]
                    {
                        accessModifier?.Token.Type,
                        staticModifier?.Token.Type,
                        mutabilityModifier?.Modifier.Type,
                        externModifier?.Token.Type,
                        boxingModifier?.Token.Type
                    }.OfType<TokenType>()).ToList();

                if (boxingModifier is not null)
                {
                    expectedTokensWithoutModifiers.Remove(TokenType.Fn);
                }
                if (mutabilityModifier is not null || staticModifier is not null)
                {
                    expectedTokensWithoutModifiers.Remove(TokenType.Class);
                    expectedTokensWithoutModifiers.Remove(TokenType.Union);
                }
                if (accessModifier is not null || staticModifier is not null || mutabilityModifier is not null || externModifier is not null || boxingModifier is not null)
                {
                    expectedTokensWithoutModifiers.Remove(TokenType.Use);
                }

                _errors.Add(allowedScopeTypes.Contains(Scope.ScopeType.Expression) && accessModifier is null && staticModifier is null
                    ? ParserError.ExpectedTokenOrExpression(null, [.. expectedTokensWithoutModifiers])
                    : ParserError.ExpectedToken(null, [.. expectedTokensWithoutModifiers]));
                break;
            }

            if (Current.Type == TokenType.Attribute && allowedScopeTypes.Contains(Scope.ScopeType.AttributeDefinition))
            {
                _errors.AddRange(attributes.Select(ParserError.UnexpectedAttribute));
                if (mutabilityModifier is not null)
                    _errors.Add(ParserError.UnexpectedModifier(mutabilityModifier.Modifier));
                if (staticModifier is not null)
                    _errors.Add(ParserError.UnexpectedModifier(staticModifier.Token));
                if (externModifier is not null)
                    _errors.Add(ParserError.UnexpectedModifier(externModifier.Token));
                if (boxingModifier is not null)
                    _errors.Add(ParserError.UnexpectedModifier(boxingModifier.Token));

                if (GetAttributeDefinition(accessModifier) is { } attributeDef)
                {
                    attributeDefinitions.Add(attributeDef);
                }
                continue;
            }

            if (Current.Type == TokenType.Use && allowedScopeTypes.Contains(Scope.ScopeType.ModuleImport))
            {
                _errors.AddRange(attributes.Select(ParserError.UnexpectedAttribute));

                if (mutabilityModifier is not null)
                    _errors.Add(ParserError.UnexpectedModifier(mutabilityModifier.Modifier));
                if (staticModifier is not null)
                    _errors.Add(ParserError.UnexpectedModifier(staticModifier.Token));
                if (accessModifier is not null)
                    _errors.Add(ParserError.UnexpectedModifier(accessModifier.Token));
                if (externModifier is not null)
                    _errors.Add(ParserError.UnexpectedModifier(externModifier.Token));
                if (boxingModifier is not null)
                    _errors.Add(ParserError.UnexpectedModifier(boxingModifier.Token));

                if (GetModuleImport() is { } moduleImport)
                {
                    moduleImports.Add(moduleImport);
                }

                continue;
            }

            if (allowedScopeTypes.Contains(Scope.ScopeType.Function) && Current.Type == TokenType.Fn)
            {
                if (boxingModifier is not null)
                    _errors.Add(ParserError.UnexpectedModifier(boxingModifier.Token));
                var functionDeclaration = GetFunctionDeclaration(accessModifier, staticModifier, mutabilityModifier, externModifier, attributes);
                if (functionDeclaration is not null)
                    functions.Add(functionDeclaration);
                continue;
            }

            if (allowedScopeTypes.Contains(Scope.ScopeType.TypeDefinition) && Current.Type is TokenType.Union or TokenType.Class)
            {
                if (mutabilityModifier is not null)
                    _errors.Add(ParserError.UnexpectedModifier(mutabilityModifier.Modifier, TokenType.Pub));
                if (staticModifier is not null)
                    _errors.Add(ParserError.UnexpectedModifier(staticModifier.Token, TokenType.Pub));

                var (union, @class) = GetTypeDefinition(accessModifier, boxingModifier, attributes);
                if (@class is not null)
                {
                    classes.Add(@class);
                }
                else if (union is not null)
                {
                    unions.Add(union);
                }

                if (!_hasNext)
                {
                    if (closingToken.HasValue)
                    {
                        logError(null);
                    }

                    break;
                }

                continue;
            }

            if (!allowedScopeTypes.Contains(Scope.ScopeType.Expression))
            {
                logError(Current);

                if (!MoveNext())
                {
                    return new Scope
                    {
                        Classes = [],
                        Expressions = [],
                        Fields = [],
                        Functions = [],
                        Unions = [],
                        Variants = [],
                        AttributeDefinitions = [],
                        ModuleImports = [],
                        SourceRange = new SourceRange(start, start)
                    };
                }
                continue;
            }

            _errors.AddRange(attributes.Select(ParserError.UnexpectedAttribute));

            var consumedTokensFromModifiers = new[] {
                accessModifier?.Token,
                mutabilityModifier?.Modifier,
                staticModifier?.Token,
                externModifier?.Token,
                boxingModifier?.Token,
            }.Where(x => x is not null).Cast<Token>().ToArray();

            if (consumedTokensFromModifiers.Length > 0)
            {
                PrependTokens(consumedTokensFromModifiers);
            }

            var beforeExpression = Current;

            var expression = PopExpression(out var consumedToken);
            if (expression is null)
            {
                if (!consumedToken)
                {
                    if (Current.Type != TokenType.Semicolon)
                    {
                        logError(Current);
                    }
                    MoveNext();
                }

                if (!_hasNext || Current.Type == TokenType.Semicolon && !MoveNext())
                {
                    if (closingToken.HasValue)
                    {
                        logError(null);
                    }
                    break;
                }

                if (Current.Type == closingToken)
                {
                    foundClosingToken = Current;
                    MoveNext();
                    break;
                }

                continue;
            }

            expressions.Add(expression);

            if (!_hasNext)
            {
                if (closingToken.HasValue)
                {
                    _errors.Add(ParserError.ExpectedToken(null, TokenType.Semicolon, closingToken.Value));
                }
                else if (expression.ExpressionType is not (
                        ExpressionType.IfExpression
                        or ExpressionType.Block
                        or ExpressionType.For
                        or ExpressionType.While
                        or ExpressionType.Match))
                {
                    _errors.Add(ParserError.ExpectedToken(null, TokenType.Semicolon));
                }

                break;
            }

            if (_hasNext && Current.Type == TokenType.Semicolon)
            {
                // drop semicolon
                if (!MoveNext() && closingToken.HasValue)
                {
                    logError(null);
                }
            }
            else
            {
                if (expression.ExpressionType is not (
                        ExpressionType.IfExpression
                        or ExpressionType.Block
                        or ExpressionType.For
                        or ExpressionType.While
                        or ExpressionType.Match))
                {
                    _errors.Add(ParserError.ExpectedToken(Current, TokenType.Semicolon));
                }
            }
        }

        var endToken = foundClosingToken ?? _lastToken.NotNull();

        return new Scope
        {
            Classes = classes,
            Expressions = expressions,
            Functions = functions,
            Fields = fields,
            Unions = unions,
            Variants = variants,
            ModuleImports = moduleImports,
            AttributeDefinitions = attributeDefinitions,
            SourceRange = new SourceRange(start, endToken.SourceSpan)
        };
    }

    private AttributeDefinition? GetAttributeDefinition(AccessModifier? accessModifier)
    {
        if (!ExpectNextIdentifier(out var identifier))
        {
            return null;
        }

        if (!ExpectNextToken(TokenType.LeftBrace))
        {
            return new AttributeDefinition(identifier, accessModifier);
        }

        if (ExpectNextToken(TokenType.RightBrace))
        {
            MoveNext();
        }

        return new AttributeDefinition(identifier, accessModifier);
    }

    private ModulePathSegment? GetModulePathSegment()
    {
        if (!ExpectCurrentIdentifier(out var identifier))
        {
            MoveNext();
            return null;
        }

        if (!MoveNext() || Current.Type is not TokenType.TripleColon)
        {
            return new ModulePathSegment(identifier, [], false);
        }

        if (!MoveNext() || Current.Type is not (TokenType.Star or TokenType.Identifier or TokenType.LeftBrace))
        {
            _errors.Add(ParserError.ExpectedToken(null, TokenType.Star, TokenType.Identifier, TokenType.LeftBrace));
            return new ModulePathSegment(identifier, [], false);
        }

        if (Current.Type == TokenType.Star)
        {
            MoveNext();
            return new ModulePathSegment(identifier, [], true);
        }

        if (Current.Type == TokenType.Identifier)
        {
            var subSegment = GetModulePathSegment();
            return new ModulePathSegment(identifier, subSegment is null ? [] : [subSegment], false);
        }

        var (subSegments, lastToken) = GetCommaSeparatedList(
            TokenType.RightBrace,
            [TokenType.Identifier],
            false,
            false,
            false,
            () =>
            {
                var segment = GetModulePathSegment();

                return segment;
            });

        return new ModulePathSegment(identifier, subSegments, false);
    }

    private ModuleImport? GetModuleImport()
    {
        if (!MoveNext() || Current.Type is not (TokenType.TripleColon or TokenType.Identifier))
        {
            _errors.Add(ParserError.ExpectedToken(_hasNext ? Current : null, TokenType.TripleColon, TokenType.Identifier));
            return null;
        }

        var isGlobalModulePath = false;
        if (Current.Type == TokenType.TripleColon)
        {
            isGlobalModulePath = true;
            if (!MoveNext())
            {
                _errors.Add(ParserError.ExpectedToken(null, TokenType.Identifier, TokenType.LeftBrace));
                return null;
            }
        }

        var segment = GetModulePathSegment();
        if (segment is null)
        {
            return null;
        }

        if (!_hasNext || Current.Type != TokenType.Semicolon)
        {
            _errors.Add(ParserError.ExpectedToken(_hasNext ? Current : null, TokenType.Semicolon, TokenType.TripleColon));
        }
        else
        {
            MoveNext();
        }

        return new ModuleImport(isGlobalModulePath, segment);
    }

    private static bool IsMember(TokenType tokenType, bool allowVariant)
    {
        return tokenType is TokenType.Pub or TokenType.Mut or TokenType.Static or TokenType.Fn or TokenType.Field or TokenType.Hash
               || (allowVariant && tokenType == TokenType.Identifier);
    }

    private (ProgramUnion? Union, ProgramClass? Class) GetTypeDefinition(AccessModifier? accessModifier, BoxingModifier? boxingModifier, IReadOnlyList<LangAttribute> attributes)
    {
        if (Current.Type == TokenType.Union)
        {
            return (GetUnionDefinition(accessModifier, boxingModifier, attributes), null);
        }

        if (Current.Type == TokenType.Class)
        {
            return (null, GetClassDefinition(accessModifier, boxingModifier, attributes));
        }

        List<TokenType> expectedTokens = [TokenType.Union, TokenType.Class];
        if (accessModifier is null)
        {
            expectedTokens.Add(TokenType.Pub);
        }
        if (boxingModifier is null)
        {
            expectedTokens.AddRange([TokenType.Unboxed, TokenType.Boxed]);
        }

        _errors.Add(ParserError.ExpectedToken(Current, expectedTokens));
        return (null, null);
    }

    private enum MemberType
    {
        Function,
        Field,
        UnionVariant
    }

    private IReadOnlyList<LangAttribute> GetAttributes()
    {
        var attributes = new List<LangAttribute>();
        while (_hasNext && Current.Type == TokenType.Hash)
        {
            var attribute = GetAttribute();
            if (attribute is null)
            {
                break;
            }
            attributes.Add(attribute);
        }

        return attributes;
    }

    private LangAttribute? GetAttribute()
    {
        var start = Current;
        if (!ExpectNextToken(TokenType.LeftSquareBracket))
        {
            return null;
        }

        if (!MoveNext())
        {
            _errors.Add(ParserError.ExpectedToken(null, TokenType.TripleColon, TokenType.Identifier));
            return null;
        }

        var isGlobalPath = false;

        var identifiers = new List<StringToken>();
        if (Current.Type == TokenType.TripleColon)
        {
            isGlobalPath = true;
            if (!ExpectNextIdentifier(out var modulePathSegment))
            {
                return null;
            }
            identifiers.Add(modulePathSegment);
        }
        // use manual check instead of `ExpectCurrentIdentifier` so we can display the `ExpectedType` error
        else if (Current is StringToken { Type: TokenType.Identifier } typeIdentifier)
        {
            identifiers.Add(typeIdentifier);
        }
        else
        {
            _errors.Add(ParserError.ExpectedToken(Current, TokenType.TripleColon, TokenType.Identifier));
            return null;
        }

        if (!MoveNext())
        {
            return new LangAttribute(
                identifiers[^1],
                new SourceRange(start.SourceSpan, identifiers[^1].SourceSpan),
                identifiers[..^1],
                isGlobalPath);
        }

        while (_hasNext && Current.Type == TokenType.TripleColon)
        {
            if (!ExpectNextIdentifier(out var identifier))
            {
                return null;
            }

            identifiers.Add(identifier);

            MoveNext();
        }

        if (isGlobalPath && identifiers.Count == 1)
        {
            _errors.Add(ParserError.ExpectedToken(_hasNext ? Current : null, TokenType.TripleColon));
            return null;
        }

        if (!ExpectCurrentToken(TokenType.RightSquareBracket))
        {
            return new LangAttribute(
                identifiers[^1],
                new SourceRange(start.SourceSpan, identifiers[^1].SourceSpan),
                identifiers[..^1],
                isGlobalPath
            );
        }


        var lastIdentifier = identifiers[^1];

        var lastToken = Current;

        MoveNext();

        return new LangAttribute(
            lastIdentifier,
            new SourceRange(start.SourceSpan, lastToken.SourceSpan),
            identifiers[..^1],
            isGlobalPath
        );
    }

    private (
        AccessModifier? AccessModifier,
        MutabilityModifier? MutabilityModifier,
        StaticModifier? StaticModifier,
        ExternModifier? ExternModifier,
        BoxingModifier? BoxingModifier
    )
        GetModifiers()
    {
        AccessModifier? accessModifier = null;
        MutabilityModifier? mutabilityModifier = null;
        StaticModifier? staticModifier = null;
        ExternModifier? externModifier = null;
        BoxingModifier? boxingModifier = null;

        HashSet<TokenType> expectedTokens = [TokenType.Mut, TokenType.Static, TokenType.Pub, TokenType.Extern, TokenType.Boxed, TokenType.Unboxed];

        while (_hasNext && Current.Type is TokenType.Pub or TokenType.Static or TokenType.Mut or TokenType.Extern or TokenType.Boxed or TokenType.Unboxed)
        {
            if (!expectedTokens.Remove(Current.Type))
            {
                _errors.Add(ParserError.DuplicateModifier(Current));
            }
            else
            {
                (accessModifier, staticModifier, mutabilityModifier, externModifier, boxingModifier) = Current.Type switch
                {
                    TokenType.Pub => (new AccessModifier(Current), staticModifier, mutabilityModifier, externModifier, null),
                    TokenType.Static => (accessModifier, new StaticModifier(Current), mutabilityModifier, externModifier, null),
                    TokenType.Mut => (accessModifier, staticModifier, new MutabilityModifier(Current), externModifier, null),
                    TokenType.Extern => (accessModifier, staticModifier, mutabilityModifier, new ExternModifier(Current), null),
                    TokenType.Unboxed or TokenType.Boxed => (accessModifier, staticModifier, mutabilityModifier, externModifier, new BoxingModifier(Current)),
                    _ => throw new UnreachableException()
                };
            }

            MoveNext();
        }

        return (accessModifier, mutabilityModifier, staticModifier, externModifier, boxingModifier);
    }

    private (LangFunction? Function, ClassField? Field, IProgramUnionVariant? Variant) GetMember(
            HashSet<MemberType> allowedScopeTypes)
    {
        if (allowedScopeTypes.Count == 0)
        {
            throw new InvalidOperationException("Expected at least one scope type");
        }

        HashSet<TokenType> expectedTokens = [];

        if (allowedScopeTypes.Contains(MemberType.Function))
            expectedTokens.Add(TokenType.Fn);
        if (allowedScopeTypes.Contains(MemberType.Field))
            expectedTokens.Add(TokenType.Field);
        if (allowedScopeTypes.Contains(MemberType.UnionVariant))
            expectedTokens.Add(TokenType.Identifier);

        var attributes = GetAttributes();
        var (accessModifier, mutabilityModifier, staticModifier, externModifier, boxingModifier) = GetModifiers();

        if (boxingModifier is not null)
        {
            _errors.Add(ParserError.UnexpectedModifier(boxingModifier.Token));
        }

        if (Current.Type == TokenType.Fn)
        {
            var function = GetFunctionDeclaration(accessModifier, staticModifier, mutabilityModifier, externModifier, attributes);
            return (function, null, null);
        }

        if (Current.Type == TokenType.Field)
        {
            foreach (var attribute in attributes)
            {
                _errors.Add(ParserError.UnexpectedAttribute(attribute));
            }

            if (externModifier is not null)
                _errors.Add(ParserError.UnexpectedModifier(externModifier.Token));

            var field = GetField(accessModifier, staticModifier, mutabilityModifier);

            return (null, field, null);
        }

        if (Current is StringToken { Type: TokenType.Identifier } name && allowedScopeTypes.Contains(MemberType.UnionVariant))
        {
            foreach (var attribute in attributes)
            {
                _errors.Add(ParserError.UnexpectedAttribute(attribute));
            }

            if (mutabilityModifier is not null)
                _errors.Add(ParserError.UnexpectedModifier(mutabilityModifier.Modifier));
            if (staticModifier is not null)
                _errors.Add(ParserError.UnexpectedModifier(staticModifier.Token));
            if (accessModifier is not null)
                _errors.Add(ParserError.UnexpectedModifier(accessModifier.Token));
            if (externModifier is not null)
                _errors.Add(ParserError.UnexpectedModifier(externModifier.Token));

            return (null, null, GetUnionVariant(name));
        }

        _errors.Add(ParserError.ExpectedToken(Current, expectedTokens.ToArray()));
        return (null, null, null);
    }

    private IProgramUnionVariant GetUnionVariant(StringToken variantName)
    {
        if (!MoveNext())
        {
            return new UnitUnionVariant(variantName);
        }

        if (Current.Type == TokenType.LeftParenthesis)
        {
            var (tupleTypes, _) = GetCommaSeparatedList(
                TokenType.RightParenthesis,
                expectedTokens: [],
                expectExpression: false,
                expectType: true,
                expectPattern: false,
                () =>
                {
                    if (!ExpectCurrentTypeIdentifier(out var identifier))
                    {
                        MoveNext();
                    }
                    return identifier;
                });

            return new TupleUnionVariant(variantName, tupleTypes);
        }

        if (Current.Type == TokenType.LeftBrace)
        {
            var scope = GetMemberList([MemberType.Field]);

            return new ClassUnionVariant
            {
                Name = variantName,
                Fields = scope.Fields
            };
        }

        return new UnitUnionVariant(variantName);
    }

    private bool ExpectCurrentIdentifier([NotNullWhen(true)] out StringToken? identifier, IReadOnlyList<TokenType>? otherExpectedTokens = null)
    {
        if (!_hasNext)
        {
            _errors.Add(ParserError.ExpectedToken(null, [.. otherExpectedTokens ?? [], TokenType.Identifier]));
            identifier = null;
            return false;
        }

        if (Current is not StringToken { Type: TokenType.Identifier } identifierToken)
        {
            _errors.Add(ParserError.ExpectedToken(Current, [.. otherExpectedTokens ?? [], TokenType.Identifier]));
            identifier = null;
            return false;
        }

        identifier = identifierToken;
        return true;
    }

    private bool ExpectNextIdentifier([NotNullWhen(true)] out StringToken? identifier)
    {
        if (!MoveNext())
        {
            _errors.Add(ParserError.ExpectedToken(null, TokenType.Identifier));
            identifier = null;
            return false;
        }

        if (Current is not StringToken { Type: TokenType.Identifier } identifierToken)
        {
            _errors.Add(ParserError.ExpectedToken(Current, TokenType.Identifier));
            identifier = null;
            return false;
        }

        identifier = identifierToken;
        return true;
    }

    private bool ExpectCurrentToken(TokenType tokenType)
    {
        if (!_hasNext || Current.Type != tokenType)
        {
            _errors.Add(ParserError.ExpectedToken(_hasNext ? Current : null, tokenType));
            return false;
        }

        return true;
    }

    private bool ExpectNextToken(TokenType tokenType)
    {
        if (!MoveNext() || Current.Type != tokenType)
        {
            _errors.Add(ParserError.ExpectedToken(_hasNext ? Current : null, tokenType));
            return false;
        }

        return true;
    }

    private bool ExpectCurrentTypeIdentifier([NotNullWhen(true)] out ITypeIdentifier? typeIdentifier)
    {
        if (!_hasNext)
        {
            _errors.Add(ParserError.ExpectedType(null));
            typeIdentifier = null;
            return false;
        }

        typeIdentifier = GetTypeIdentifier();

        return typeIdentifier is not null;
    }

    private bool ExpectNextNamedTypeIdentifier([NotNullWhen(true)] out NamedTypeIdentifier? typeIdentifier)
    {
        if (!MoveNext())
        {
            _errors.Add(ParserError.ExpectedType(null));
            typeIdentifier = null;
            return false;
        }

        Token? boxingSpecifier = null;
        if (Current is { Type: TokenType.Boxed or TokenType.Unboxed })
        {
            boxingSpecifier = Current;
            if (!MoveNext())
            {
                _errors.Add(ParserError.ExpectedTypeName(null));
                typeIdentifier = null;
                return false;
            }
        }

        typeIdentifier = GetNamedTypeIdentifier(boxingSpecifier);

        return typeIdentifier is not null;
    }

    private bool ExpectNextTypeIdentifier([NotNullWhen(true)] out ITypeIdentifier? typeIdentifier)
    {
        if (!MoveNext())
        {
            _errors.Add(ParserError.ExpectedType(null));
            typeIdentifier = null;
            return false;
        }

        typeIdentifier = GetTypeIdentifier();

        return typeIdentifier is not null;
    }

    private bool ExpectNextExpression([NotNullWhen(true)] out IExpression? expression)
    {
        return ExpectNextExpression(null, out expression);
    }

    private bool ExpectNextExpression(uint? currentBindingStrength, [NotNullWhen(true)] out IExpression? expression)
    {
        if (!MoveNext())
        {
            _errors.Add(ParserError.ExpectedExpression(null));
            expression = null;
            return false;
        }

        var beforeExpression = Current;
        expression = PopExpression(currentBindingStrength);

        if (expression is null)
        {
            _errors.Add(ParserError.ExpectedExpression(beforeExpression));
        }

        return expression is not null;
    }

    private ClassField? GetField(AccessModifier? accessModifier, StaticModifier? staticModifier,
        MutabilityModifier? mutabilityModifier)
    {
        if (!ExpectNextIdentifier(out var name))
        {
            return null;
        }

        if (!ExpectNextToken(TokenType.Colon))
        {
            return new ClassField(accessModifier, staticModifier, mutabilityModifier, name, null, null);
        }

        if (!ExpectNextTypeIdentifier(out var type))
        {
            return new ClassField(accessModifier, staticModifier, mutabilityModifier, name, null, null);
        }

        IExpression? valueExpression = null;

        if (_hasNext && Current.Type == TokenType.Equals)
        {
            ExpectNextExpression(out valueExpression);
        }

        return new ClassField(accessModifier, staticModifier, mutabilityModifier, name, type, valueExpression);
    }

    private (List<StringToken> items, Token? lastToken) GetTypeParameterList()
    {
        return GetCommaSeparatedList(
            TokenType.RightAngleBracket,
            [TokenType.Identifier],
            expectExpression: false,
            expectType: false,
            expectPattern: false,
            () =>
            {
                ExpectCurrentIdentifier(out var typeParameter, [TokenType.RightAngleBracket]);
                MoveNext();

                return typeParameter;
            });
    }

    private ProgramUnion? GetUnionDefinition(AccessModifier? accessModifier, BoxingModifier? boxingModifier, IReadOnlyList<LangAttribute> attributes)
    {
        if (!ExpectNextIdentifier(out var name))
        {
            MoveNext();
            return null;
        }

        if (!MoveNext())
        {
            _errors.Add(ParserError.ExpectedToken(null, TokenType.LeftAngleBracket, TokenType.LeftBrace));
            return new ProgramUnion(accessModifier, name, [], [], [], boxingModifier, attributes);
        }

        IReadOnlyList<StringToken>? typeParameters = null;

        if (Current.Type == TokenType.LeftAngleBracket)
        {
            (typeParameters, _) = GetTypeParameterList();

            if (!_hasNext)
            {
                _errors.Add(ParserError.ExpectedToken(null, TokenType.LeftBrace));
                return new ProgramUnion(accessModifier, name, typeParameters, [], [], boxingModifier, attributes);
            }
        }

        if (Current.Type != TokenType.LeftBrace)
        {
            _errors.Add(ParserError.ExpectedToken(Current, typeParameters is not null ? [TokenType.LeftBrace] : [TokenType.LeftBrace, TokenType.LeftAngleBracket]));
            MoveNext();
            return new ProgramUnion(accessModifier, name, typeParameters ?? [], [], [], boxingModifier, attributes);
        }

        typeParameters ??= [];

        var scope = GetMemberList([MemberType.Function, MemberType.UnionVariant]);

        return new ProgramUnion(
            accessModifier,
            name,
            typeParameters,
            scope.Functions,
            scope.Variants,
            boxingModifier,
            attributes);
    }

    private ProgramClass? GetClassDefinition(AccessModifier? accessModifier, BoxingModifier? boxingModifier, IReadOnlyList<LangAttribute> attributes)
    {
        if (!ExpectNextIdentifier(out var name))
        {
            MoveNext();
            return null;
        }

        if (!MoveNext())
        {
            _errors.Add(ParserError.ExpectedToken(null, TokenType.LeftBrace, TokenType.LeftAngleBracket));
            return new ProgramClass(accessModifier, name, [], [], [], boxingModifier, attributes);
        }

        IReadOnlyList<StringToken>? typeParameters = null;

        if (Current.Type == TokenType.LeftAngleBracket)
        {
            typeParameters = GetTypeParameterList().items;

            if (!_hasNext)
            {
                _errors.Add(ParserError.ExpectedToken(null, TokenType.LeftBrace));
                return new ProgramClass(accessModifier, name, typeParameters, [], [], boxingModifier, attributes);
            }
        }

        if (Current.Type != TokenType.LeftBrace)
        {
            _errors.Add(ParserError.ExpectedToken(Current, typeParameters is null ? [TokenType.LeftBrace, TokenType.LeftAngleBracket] : [TokenType.LeftBrace]));
            MoveNext();
            return new ProgramClass(accessModifier, name, typeParameters ?? [], [], [], boxingModifier, attributes);
        }

        typeParameters ??= [];

        var scope = GetMemberList([MemberType.Function, MemberType.Field]);

        return new ProgramClass(accessModifier, name, typeParameters, scope.Functions, scope.Fields, boxingModifier, attributes);
    }

    private IConstraint? GetConstraint()
    {
        var start = Current;
        if (!ExpectNextNamedTypeIdentifier(out var constrainedType))
        {
            return null;
        }

        if (!ExpectCurrentToken(TokenType.Colon))
        {
            return null;
        }

        if (!MoveNext())
        {
            _errors.Add(ParserError.ExpectedConstraint(null));
            return null;
        }

        if (Current.Type == TokenType.Boxed)
        {
            var end = Current;
            if (!MoveNext())
            {
                return new BoxedConstraint(constrainedType, new SourceRange(start.SourceSpan, end.SourceSpan));
            }

            if (TryGetTypeIdentifier() is { } boxedOfType)
            {
                return new BoxedOfConstraint(constrainedType, boxedOfType, boxedOfType.SourceRange with { Start = start.SourceSpan });
            }

            return new BoxedConstraint(constrainedType, new SourceRange(start.SourceSpan, end.SourceSpan));
        }
        if (Current.Type == TokenType.Unboxed)
        {
            var end = Current;
            if (!MoveNext())
            {
                return new UnboxedConstraint(constrainedType, new SourceRange(start.SourceSpan, end.SourceSpan));
            }

            if (TryGetTypeIdentifier() is { } unboxedOfType)
            {
                return new UnboxedOfConstraint(constrainedType, unboxedOfType, unboxedOfType.SourceRange with { Start = start.SourceSpan });
            }

            return new UnboxedConstraint(constrainedType, new SourceRange(start.SourceSpan, end.SourceSpan));
        }

        _errors.Add(ParserError.ExpectedConstraint(Current));

        return null;
    }

    private LangFunction? GetFunctionDeclaration(
        AccessModifier? accessModifier,
        StaticModifier? staticModifier,
        MutabilityModifier? mutabilityModifier,
        ExternModifier? externModifier,
        IReadOnlyList<LangAttribute> attributes)
    {
        if (!ExpectNextIdentifier(out var nameToken))
        {
            MoveNext();
            return null;
        }

        if (!MoveNext())
        {
            _errors.Add(ParserError.ExpectedToken(null, TokenType.LeftAngleBracket, TokenType.LeftParenthesis));
            return new LangFunction(
                accessModifier,
                staticModifier,
                mutabilityModifier,
                nameToken,
                [],
                [],
                null,
                null,
                null,
                externModifier,
                [],
                attributes);
        }

        IReadOnlyList<StringToken>? typeParameters = null;

        if (Current.Type == TokenType.LeftAngleBracket)
        {
            (typeParameters, var lastToken) = GetTypeParameterList();

            if (!_hasNext)
            {
                if (lastToken is { Type: TokenType.RightAngleBracket })
                {
                    _errors.Add(ParserError.ExpectedToken(null, TokenType.LeftParenthesis));
                }
                return new LangFunction(accessModifier, staticModifier, mutabilityModifier, nameToken, typeParameters, [], null,
                    null, null, externModifier, [], attributes);
            }
        }

        if (Current.Type != TokenType.LeftParenthesis)
        {
            _errors.Add(ParserError.ExpectedToken(Current, typeParameters is null ? [TokenType.LeftParenthesis, TokenType.LeftAngleBracket] : [TokenType.LeftParenthesis]));
            MoveNext();
            return new LangFunction(accessModifier, staticModifier, mutabilityModifier, nameToken, typeParameters ?? [], [], null,
                null, null, externModifier, [], attributes);
        }
        typeParameters ??= [];

        var (parameterList, parameterListLastToken) = GetCommaSeparatedList(
            TokenType.RightParenthesis,
            expectedTokens: [TokenType.Identifier, TokenType.Mut],
            expectExpression: false,
            expectType: false,
            expectPattern: false,
            () =>
            {
                MutabilityModifier? parameterMutabilityModifier = null;

                if (Current.Type == TokenType.Mut)
                {
                    parameterMutabilityModifier = new MutabilityModifier(Current);
                    if (!MoveNext())
                    {
                        _errors.Add(ParserError.ExpectedToken(null, TokenType.Identifier));
                        return null;
                    }
                }

                if (Current is not StringToken { Type: TokenType.Identifier } parameterName)
                {
                    _errors.Add(ParserError.ExpectedToken(Current, parameterMutabilityModifier is null ? [TokenType.Mut, TokenType.Identifier] : [TokenType.Identifier]));
                    MoveNext();
                    return null;
                }

                if (!ExpectNextToken(TokenType.Colon))
                {
                    return new FunctionParameter(null, parameterMutabilityModifier, parameterName);
                }

                ExpectNextTypeIdentifier(out var parameterType);

                return new FunctionParameter(parameterType, parameterMutabilityModifier, parameterName);
            });

        ITypeIdentifier? returnType = null;

        if (!_hasNext)
        {
            return new LangFunction(accessModifier, staticModifier, mutabilityModifier, nameToken, typeParameters, parameterList, null,
                null, null, externModifier, [], attributes);
        }

        Token? returnMutModifier = null;
        if (Current.Type == TokenType.Colon)
        {
            if (!MoveNext())
            {
                _errors.Add(ParserError.ExpectedTypeOrToken(null, TokenType.Mut));

                return new LangFunction(accessModifier, staticModifier, mutabilityModifier, nameToken, typeParameters, parameterList, null,
                    null, null, externModifier, [], attributes);
            }

            if (Current.Type == TokenType.Mut)
            {
                returnMutModifier = Current;
                if (!MoveNext())
                {
                    _errors.Add(ParserError.ExpectedType(null));
                    return new LangFunction(accessModifier, staticModifier, mutabilityModifier, nameToken, typeParameters, parameterList, null,
                        returnMutModifier, null, externModifier, [], attributes);
                }
            }

            if (!ExpectCurrentTypeIdentifier(out returnType))
            {
                MoveNext();
                return new LangFunction(accessModifier, staticModifier, mutabilityModifier, nameToken, typeParameters, parameterList, null,
                    returnMutModifier, null, externModifier, [], attributes);
            }

            if (!_hasNext)
            {
                return new LangFunction(accessModifier, staticModifier, mutabilityModifier, nameToken, typeParameters, parameterList, returnType,
                    returnMutModifier, null, externModifier, [], attributes);
            }
        }

        var constraints = new List<IConstraint>();

        while (_hasNext && Current.Type == TokenType.Where)
        {
            if (GetConstraint() is { } constraint)
            {
                constraints.Add(constraint);
            }
        }

        if (!_hasNext || Current.Type != TokenType.LeftBrace)
        {
            return new LangFunction(accessModifier, staticModifier, mutabilityModifier, nameToken, typeParameters, parameterList, returnType,
                returnMutModifier, null, externModifier, constraints, attributes);
        }

        var scope = GetScope(TokenType.RightBrace, [Scope.ScopeType.Expression, Scope.ScopeType.Function, Scope.ScopeType.ModuleImport]);

        return new LangFunction(accessModifier, staticModifier, mutabilityModifier, nameToken, typeParameters, parameterList, returnType,
            returnMutModifier, new Block([.. scope.Expressions.Select(x => new ExpressionValue(x))], scope.Functions, scope.ModuleImports), externModifier, constraints, attributes);
    }

    private ITypeIdentifier? TryGetTypeIdentifier(Token? boxingSpecifier = null)
    {
        return Current switch
        {
            StringToken { Type: TokenType.Identifier, StringValue: "Fn" } stringToken => GetFunctionTypeIdentifier(boxingSpecifier is null ? null : new BoxingModifier(boxingSpecifier), stringToken),
            { Type: TokenType.Boxed or TokenType.Unboxed } => BoxingSpecifier(),
            StringToken { Type: TokenType.Identifier } or { Type: TokenType.TripleColon } => GetNamedTypeIdentifier(boxingSpecifier),
            { Type: TokenType.LeftParenthesis } => GetTupleTypeIdentifier(boxingSpecifier),
            { Type: TokenType.LeftSquareBracket } => GetArrayTypeIdentifier(boxingSpecifier),
            _ => null
        };

        ITypeIdentifier? BoxingSpecifier()
        {
            if (boxingSpecifier is not null)
            {
                _errors.Add(ParserError.ExpectedTypeName(Current));
            }
            var innerBoxingSpecifier = Current;

            if (!MoveNext())
            {
                _errors.Add(ParserError.ExpectedTypeName(null));
                return null;
            }

            return GetTypeIdentifier(innerBoxingSpecifier);
        }
    }

    private ITypeIdentifier? GetTypeIdentifier(Token? boxingSpecifier = null)
    {
        var start = Current;
        return Current switch
        {
            StringToken { Type: TokenType.Identifier, StringValue: "Fn" } stringToken => GetFunctionTypeIdentifier(boxingSpecifier is null ? null : new BoxingModifier(boxingSpecifier), stringToken),
            { Type: TokenType.Boxed or TokenType.Unboxed } => BoxingSpecifier(),
            StringToken { Type: TokenType.Identifier } or { Type: TokenType.TripleColon } => GetNamedTypeIdentifier(boxingSpecifier),
            { Type: TokenType.LeftParenthesis } => GetTupleTypeIdentifier(boxingSpecifier),
            { Type: TokenType.LeftSquareBracket } => GetArrayTypeIdentifier(boxingSpecifier),
            { Type: TokenType.VariantOf } => GetVariantOfTypeIdentifier(boxingSpecifier),
            _ => DefaultCase()
        };

        ITypeIdentifier? GetVariantOfTypeIdentifier(Token? boxingSpecifier)
        {
            if (boxingSpecifier is not null)
            {
                _errors.Add(ParserError.VariantOfWithBoxingSpecifier(boxingSpecifier.SourceSpan.ToRange()));
            }

            if (!ExpectNextTypeIdentifier(out var type))
            {
                return new VariantOfTypeIdentifier(null, start.SourceSpan.ToRange());
            }

            if (type is not NamedTypeIdentifier)
            {
                _errors.Add(ParserError.VariantOfNonNamedTypeIdentifier(type.SourceRange));
            }

            return new VariantOfTypeIdentifier(type as NamedTypeIdentifier, type.SourceRange with { Start = start.SourceSpan });
        }

        ITypeIdentifier? BoxingSpecifier()
        {
            if (boxingSpecifier is not null)
            {
                _errors.Add(ParserError.ExpectedTypeName(Current));
            }
            var innerBoxingSpecifier = Current;

            if (!MoveNext())
            {
                _errors.Add(ParserError.ExpectedTypeName(null));
                return null;
            }

            return GetTypeIdentifier(innerBoxingSpecifier);
        }

        ITypeIdentifier? DefaultCase()
        {
            _errors.Add(ParserError.ExpectedType(Current));
            return null;
        }
    }

    private ITypeIdentifier? GetArrayTypeIdentifier(Token? boxingSpecifier)
    {
        var sourceStart = boxingSpecifier?.SourceSpan ?? Current.SourceSpan;

        if (!ExpectNextTypeIdentifier(out var elementTypeIdentifier))
        {
            return null;
        }

        if (!_hasNext)
        {
            _errors.Add(ParserError.ExpectedToken(null, TokenType.Semicolon, TokenType.RightSquareBracket));
            return null;
        }

        if (Current.Type == TokenType.RightSquareBracket)
        {
            var squareBracket = Current;
            MoveNext();
            return new ArrayTypeIdentifier(elementTypeIdentifier, null, boxingSpecifier, new SourceRange(sourceStart, squareBracket.SourceSpan));
        }

        if (Current.Type != TokenType.Semicolon)
        {
            _errors.Add(ParserError.ExpectedToken(Current, TokenType.Semicolon, TokenType.RightSquareBracket));
            return null;
        }

        if (!ExpectNextToken(TokenType.IntLiteral) || Current is not IntToken lengthSpecifier)
        {
            return null;
        }

        ExpectNextToken(TokenType.RightSquareBracket);

        var end = _hasNext ? Current : lengthSpecifier;

        MoveNext();

        return new ArrayTypeIdentifier(
            elementTypeIdentifier,
            lengthSpecifier,
            boxingSpecifier,
            new SourceRange(sourceStart, end.SourceSpan));
    }

    private ITypeIdentifier GetTupleTypeIdentifier(Token? boxingSpecifier)
    {
        var sourceStart = boxingSpecifier?.SourceSpan ?? Current.SourceSpan;
        var (members, lastToken) = GetCommaSeparatedList(
            TokenType.RightParenthesis,
            expectedTokens: [],
            expectExpression: false,
            expectType: true,
            expectPattern: false,
            () =>
            {
                var tupleMember = GetTypeIdentifier();
                if (tupleMember is null)
                {
                    MoveNext();
                }

                return tupleMember;
            });

        if (members.Count == 0 && lastToken is not null)
        {
            return new UnitTypeIdentifier(new SourceRange(sourceStart, lastToken.SourceSpan));
        }

        return new TupleTypeIdentifier(members, boxingSpecifier, new SourceRange(sourceStart, lastToken?.SourceSpan ?? sourceStart));
    }

    private FnTypeIdentifier GetFunctionTypeIdentifier(BoxingModifier? boxingModifier, StringToken fnToken)
    {
        if (!ExpectNextToken(TokenType.LeftParenthesis))
        {
            return new FnTypeIdentifier([], null, null, boxingModifier, new SourceRange(fnToken.SourceSpan, fnToken.SourceSpan));
        }

        var leftParenthesisToken = Current;

        var (parameters, lastToken) = GetCommaSeparatedList(
            TokenType.RightParenthesis,
            [],
            expectExpression: false,
            expectType: true,
            expectPattern: false,
            () =>
            {
                var isMut = false;
                if (Current.Type == TokenType.Mut)
                {
                    isMut = true;
                    MoveNext();
                }

                if (!_hasNext)
                {
                    return null;
                }

                var type = GetTypeIdentifier();
                if (type is null)
                {
                    MoveNext();
                    return null;
                }

                return new FnTypeIdentifierParameter(type, isMut);
            });

        lastToken ??= leftParenthesisToken;

        if (!_hasNext || Current.Type != TokenType.Colon)
        {
            return new FnTypeIdentifier(parameters, ReturnType: null, null, boxingModifier, new SourceRange(fnToken.SourceSpan, lastToken.SourceSpan));
        }

        if (!MoveNext())
        {
            _errors.Add(ParserError.ExpectedTypeOrToken(null, TokenType.Mut));
            return new FnTypeIdentifier(parameters, ReturnType: null, null, boxingModifier, new SourceRange(fnToken.SourceSpan, lastToken.SourceSpan));
        }

        Token? returnMutabilityModifier = null;
        if (Current.Type == TokenType.Mut)
        {
            returnMutabilityModifier = Current;
            if (!MoveNext())
            {
                _errors.Add(ParserError.ExpectedType(null));
            }
        }

        ExpectCurrentTypeIdentifier(out var returnType);

        return new FnTypeIdentifier(parameters, ReturnType: returnType, returnMutabilityModifier, boxingModifier, new SourceRange(fnToken.SourceSpan, lastToken.SourceSpan));
    }

    private NamedTypeIdentifier? GetNamedTypeIdentifier(Token? boxingSpecifier)
    {
        var isGlobalPath = false;

        var identifiers = new List<StringToken>();
        if (Current.Type == TokenType.TripleColon)
        {
            isGlobalPath = true;
            if (!ExpectNextIdentifier(out var modulePathSegment))
            {
                return null;
            }
            identifiers.Add(modulePathSegment);
        }
        // use manual check instead of `ExpectCurrentIdentifier` so we can display the `ExpectedType` error
        else if (Current is StringToken { Type: TokenType.Identifier } typeIdentifier)
        {
            identifiers.Add(typeIdentifier);
        }
        else
        {
            _errors.Add(boxingSpecifier is null
                ? ParserError.ExpectedType(Current)
                : ParserError.ExpectedTypeName(Current));
            return null;
        }

        if (!MoveNext())
        {
            return new NamedTypeIdentifier(
                identifiers[^1],
                [],
                boxingSpecifier,
                identifiers[..^1],
                false,
                new SourceRange(
                    boxingSpecifier?.SourceSpan ?? identifiers[0].SourceSpan,
                    identifiers[0].SourceSpan));
        }

        while (_hasNext && Current.Type == TokenType.TripleColon)
        {
            if (!ExpectNextIdentifier(out var identifier))
            {
                return null;
            }

            identifiers.Add(identifier);

            MoveNext();
        }

        if (isGlobalPath && identifiers.Count == 1)
        {
            _errors.Add(ParserError.ExpectedToken(_hasNext ? Current : null, TokenType.TripleColon));
            return null;
        }

        var typeArguments = new List<ITypeIdentifier>();
        Token? lastToken = null;
        if (_hasNext && Current.Type == TokenType.Turbofish)
        {
            (typeArguments, lastToken) = GetCommaSeparatedList(
                TokenType.RightAngleBracket,
                expectedTokens: [],
                expectExpression: false,
                expectType: true,
                expectPattern: false,
                () =>
                {
                    var typeArgument = GetTypeIdentifier();
                    if (typeArgument is null)
                    {
                        MoveNext();
                    }
                    return typeArgument;
                });
        }

        var lastIdentifier = identifiers[^1];

        return new NamedTypeIdentifier(
            lastIdentifier,
            typeArguments,
            boxingSpecifier,
            [.. identifiers[..^1]],
            isGlobalPath,
            new SourceRange(boxingSpecifier?.SourceSpan ?? lastIdentifier.SourceSpan, lastToken?.SourceSpan ?? lastIdentifier.SourceSpan));
    }



    private IExpression? MatchTokenToExpression(IExpression? previousExpression, out bool consumedToken)
    {
        consumedToken = true;
        var expression = Current.Type switch
        {
            // value accessors
            TokenType.StringLiteral
                or TokenType.CharLiteral
                or TokenType.IntLiteral
                or TokenType.True
                or TokenType.False => GetLiteralExpression(),
            TokenType.Var => GetVariableDeclaration(),
            TokenType.LeftBrace => GetBlockExpression(),
            TokenType.If => GetIfExpression(),
            TokenType.While => GetWhile(),
            TokenType.For => GetFor(),
            TokenType.Break => GetBreak(),
            TokenType.Grab => GetGrab(),
            TokenType.Continue => GetContinue(),
            TokenType.LeftParenthesis => GetParenthesizedExpression(previousExpression),
            TokenType.Return => GetMethodReturn(),
            TokenType.New => GetInitializer(),
            TokenType.Semicolon => throw new UnreachableException("PopExpression should have handled semicolon"),
            TokenType.Dot => GetMemberAccess(previousExpression),
            TokenType.DoubleColon => GetStaticMemberAccess(previousExpression),
            TokenType.LeftSquareBracket when previousExpression is null => GetCollectionExpression(),
            TokenType.LeftSquareBracket => GetIndexExpression(previousExpression),
            TokenType.Todo or TokenType.Identifier or TokenType.TripleColon => GetVariableAccess(),
            TokenType.Matches => GetMatchesExpression(previousExpression),
            TokenType.Match => GetMatchExpression(),
            TokenType.Unboxed or TokenType.Boxed or TokenType.VariantOf => GetTypeIdentifierExpression(),
            _ when TryGetBinaryOperatorType(Current.Type, out var binaryOperatorType)
                && TryGetUnaryOperatorType(Current.Type, out var unaryOperatorType) => GetUnaryOrBinaryOperatorExpression(
                previousExpression,
                Current,
                binaryOperatorType.Value,
                unaryOperatorType.Value),
            _ when TryGetBinaryOperatorType(Current.Type, out var binaryOperatorType) => GetBinaryOperatorExpression(
                previousExpression,
                binaryOperatorType.Value),
            _ when TryGetUnaryOperatorType(Current.Type, out var unaryOperatorType) => GetUnaryOperatorExpression(
                previousExpression, Current, unaryOperatorType.Value),
            _ => DefaultCase(out consumedToken)
        };

        return expression;

        static IExpression? DefaultCase(out bool consumedToken)
        {
            consumedToken = false;
            return null;
        }
    }

    private IndexExpression GetIndexExpression(IExpression collection)
    {
        var end = Current.SourceSpan;
        if (!ExpectNextExpression(out var index))
        {
            return new IndexExpression(new ExpressionValue(collection), null,
                collection.SourceRange with { End = end });
        }

        end = index.SourceRange.End;

        if (ExpectCurrentToken(TokenType.RightSquareBracket))
        {
            end = Current.SourceSpan;
            MoveNext();
        }

        return new IndexExpression(
            new ExpressionValue(collection),
            new ExpressionValue(index),
            collection.SourceRange with { End = end });
    }

    private IExpression? GetCollectionExpression()
    {
        var start = Current;

        if (!MoveNext())
        {
            _errors.Add(ParserError.ExpectedTokenOrExpression(null, TokenType.Boxed, TokenType.Unboxed, TokenType.RightSquareBracket));
            return null;
        }

        Token? boxingSpecifier = null;
        if (Current.Type is TokenType.Boxed or TokenType.Unboxed)
        {
            boxingSpecifier = Current;
            ExpectNextToken(TokenType.Semicolon);

            if (!MoveNext())
            {
                _errors.Add(ParserError.ExpectedTokenOrExpression(null, TokenType.RightSquareBracket));
                return null;
            }
        }

        if (Current.Type == TokenType.RightSquareBracket)
        {
            var end = Current;
            MoveNext();

            return new CollectionExpression([], boxingSpecifier, new SourceRange(
                start.SourceSpan, end.SourceSpan));
        }

        var beforeExpression = Current;
        var firstElement = PopExpression();
        if (firstElement is null)
        {
            _errors.Add(ParserError.ExpectedExpression(beforeExpression));
            return null;
        }

        if (!_hasNext)
        {
            _errors.Add(ParserError.ExpectedToken(null, TokenType.Semicolon, TokenType.Comma, TokenType.RightSquareBracket));
            return null;
        }

        switch (Current.Type)
        {
            case TokenType.Comma:
                break;
            case TokenType.RightSquareBracket:
                {
                    var end = Current;
                    MoveNext();

                    return new CollectionExpression(
                        [new ExpressionValue(firstElement)],
                        boxingSpecifier,
                        new SourceRange(start.SourceSpan, end.SourceSpan));
                }
            case TokenType.Semicolon:
                {
                    if (!ExpectNextToken(TokenType.IntLiteral) || Current is not IntToken intToken)
                    {
                        return null;
                    }

                    ExpectNextToken(TokenType.RightSquareBracket);

                    var lastToken = _hasNext ? Current : intToken;

                    MoveNext();

                    return new FillCollectionExpression(new ExpressionValue(firstElement), intToken, boxingSpecifier, new SourceRange(
                        start.SourceSpan, lastToken.SourceSpan));
                }
            default:
                {
                    _errors.Add(ParserError.ExpectedToken(Current, TokenType.Semicolon, TokenType.Comma, TokenType.RightSquareBracket));
                    return null;
                }
        }

        var comma = Current;

        var (expressions, last) = GetCommaSeparatedList(
            TokenType.RightSquareBracket,
            expectedTokens: [],
            expectExpression: true,
            expectType: false,
            expectPattern: false,
            () =>
            {
                var expr = PopExpression(out var consumedToken);
                if (!consumedToken)
                {
                    _errors.Add(ParserError.ExpectedExpression(_hasNext ? Current : null));
                    MoveNext();
                }
                return expr;
            });

        return new CollectionExpression(
            [..expressions.Select(x => new ExpressionValue(x)).Prepend(new ExpressionValue(firstElement))],
            boxingSpecifier,
            new SourceRange(start.SourceSpan, last?.SourceSpan ?? comma.SourceSpan));
    }

    private IExpression? GetUnaryOrBinaryOperatorExpression(
        IExpression? previousExpression,
        Token currentToken,
        BinaryOperatorType binaryOperatorType,
        UnaryOperatorType unaryOperatorType)
    {
        // -b     - unary,  previousExpression == null, isPrefix = true
        // a - b  - binary, previousExpression != null, isPrefix = true
        // a * b? - unary,  previousExpression != null, isPrefix = false
        // a * !b - unary,  previousExpression == null, isPrefix = true
        // a * -b - unary,  previousExpression == null, isPrefix = true

        if (previousExpression is not null && unaryOperatorType.IsPrefix())
        {
            return GetBinaryOperatorExpression(previousExpression, binaryOperatorType);
        }

        return GetUnaryOperatorExpression(previousExpression, currentToken, unaryOperatorType);
    }


    private TypeIdentifierExpression? GetTypeIdentifierExpression()
    {
        var typeIdentifier = GetTypeIdentifier();
        if (typeIdentifier is null)
        {
            return null;
        }

        return new TypeIdentifierExpression(typeIdentifier);
    }

    private MatchExpression? GetMatchExpression()
    {
        var matchToken = Current;
        if (!ExpectNextToken(TokenType.LeftParenthesis) || !ExpectNextExpression(out var valueExpression) || !ExpectCurrentToken(TokenType.RightParenthesis))
        {
            MoveNext();
            return null;
        }

        var rightParenthesis = Current;

        if (!ExpectNextToken(TokenType.LeftBrace))
        {
            return new MatchExpression(new ExpressionValue(valueExpression), [], new SourceRange(matchToken.SourceSpan, rightParenthesis.SourceSpan));
        }

        var (arms, lastToken) = GetCommaSeparatedList(
            TokenType.RightBrace,
            expectedTokens: [],
            expectExpression: false,
            expectType: false,
            expectPattern: true,
            () =>
            {
                var pattern = GetPattern();
                if (pattern is null)
                {
                    return null;
                }

                if (!ExpectCurrentToken(TokenType.EqualsArrow))
                {
                    return new MatchArm(pattern, null);
                }

                ExpectNextExpression(out var armExpression);

                return new MatchArm(pattern, armExpression is null ? null : new ExpressionValue(armExpression));
            });

        return new MatchExpression(new ExpressionValue(valueExpression), arms, new SourceRange(matchToken.SourceSpan, lastToken?.SourceSpan ?? matchToken.SourceSpan));
    }

    private IExpression GetParenthesizedExpression(IExpression? previousExpression)
    {
        if (previousExpression is not null)
        {
            return GetMethodCall(previousExpression);
        }

        return GetTupleExpression();
    }

    private TupleExpression GetTupleExpression()
    {
        var startToken = Current;
        var (elements, lastToken) =
            GetCommaSeparatedList(
                TokenType.RightParenthesis,
                expectedTokens: [],
                expectExpression: true,
                expectType: false,
                expectPattern: false,
                () =>
                {
                    var expr = PopExpression(out var consumedToken);
                    if (!consumedToken)
                    {
                        _errors.Add(ParserError.ExpectedExpression(_hasNext ? Current : null));
                        MoveNext();
                    }

                    return expr;
                });

        return new TupleExpression([..elements.Select(x => new ExpressionValue(x))], new SourceRange(startToken.SourceSpan, lastToken?.SourceSpan ?? startToken.SourceSpan));
    }

    private MatchesExpression? GetMatchesExpression(IExpression? previousExpression)
    {
        var matchesToken = Current;
        if (previousExpression is null)
        {
            _errors.Add(ParserError.ExpectedExpression(Current));
            MoveNext();
            return null;
        }

        if (!MoveNext())
        {
            _errors.Add(ParserError.ExpectedPattern(null));
            return new MatchesExpression(new ExpressionValue(previousExpression), null,
                previousExpression.SourceRange with { End = matchesToken.SourceSpan });
        }

        var pattern = GetPattern();

        return new MatchesExpression(new ExpressionValue(previousExpression), pattern, previousExpression.SourceRange with { });
    }

    private IPattern? GetPattern()
    {
        var start = Current.SourceSpan;
        if (Current.Type == TokenType.Underscore)
        {
            var end = Current.SourceSpan;
            MoveNext();

            return new DiscardPattern(new SourceRange(start, end));
        }

        var isMut = false;

        if (Current.Type == TokenType.Var)
        {
            if (!MoveNext())
            {
                _errors.Add(ParserError.ExpectedToken(null, TokenType.Mut, TokenType.Identifier));
                return null;
            }

            if (Current.Type == TokenType.Mut)
            {
                isMut = true;
                MoveNext();
            }

            if (!_hasNext || Current is not StringToken { Type: TokenType.Identifier } variableName)
            {
                _errors.Add(ParserError.ExpectedToken(
                    _hasNext ? Current : null,
                    isMut ? [TokenType.Identifier] : [TokenType.Identifier, TokenType.Mut]));
                return null;
            }

            var end = Current.SourceSpan;
            MoveNext();

            return new VariableDeclarationPattern(variableName, new SourceRange(start, end), isMut);
        }

        if (Current.Type is not (TokenType.Identifier or TokenType.Boxed or TokenType.Unboxed or TokenType.DoubleColon or TokenType.VariantOf))
        {
            _errors.Add(ParserError.ExpectedPattern(Current));
            MoveNext();
            return null;
        }

        var type = GetTypeIdentifier() ?? throw new UnreachableException();

        if (!_hasNext)
        {
            return new TypePattern(type, null, false, type.SourceRange with { Start = start });
        }

        StringToken? variantName = null;

        if (Current.Type == TokenType.DoubleColon)
        {
            if (!ExpectNextIdentifier(out variantName))
            {
                MoveNext();
                return new UnionVariantPattern(type, null, null, false, SourceRange.Default);
            }

            MoveNext();
        }

        if (!_hasNext && variantName is not null)
        {
            return new UnionVariantPattern(type, variantName, null, false, new SourceRange(start, variantName.SourceSpan));
        }

        if (Current.Type == TokenType.Var)
        {
            var endToken = Current;
            if (!MoveNext())
            {
                _errors.Add(ParserError.ExpectedToken(null, TokenType.Mut, TokenType.Identifier));
                return variantName is null
                    ? new TypePattern(type, null, false, new SourceRange(start, endToken.SourceSpan))
                    : new UnionVariantPattern(type, variantName, null, false, new SourceRange(start, endToken.SourceSpan));
            }

            endToken = Current;
            if (Current.Type == TokenType.Mut)
            {
                isMut = true;
                MoveNext();
            }

            StringToken? variableName = null;
            if (!_hasNext || Current is not StringToken { Type: TokenType.Identifier } found)
            {
                _errors.Add(ParserError.ExpectedToken(
                    _hasNext ? Current : null,
                    isMut ? [TokenType.Identifier] : [TokenType.Identifier, TokenType.Mut]));

                // couldn't find identifier, so set isMut to false
                isMut = false;
            }
            else
            {
                variableName = found;
            }

            if (variableName is not null)
            {
                endToken = variableName;
            }

            if (_hasNext)
            {
                MoveNext();
            }

            return variantName is null
                ? new TypePattern(type, variableName, isMut, new SourceRange(start, endToken.SourceSpan))
                : new UnionVariantPattern(type, variantName, variableName, isMut, new SourceRange(start, endToken.SourceSpan));
        }

        if (variantName is not null && Current.Type == TokenType.LeftParenthesis)
        {
            var endToken = Current;
            var (patterns, patternsLastToken) = GetCommaSeparatedList(
                TokenType.RightParenthesis,
                expectedTokens: [],
                expectExpression: false,
                expectType: false,
                expectPattern: true,
                GetPattern);

            if (patternsLastToken is not null)
            {
                endToken = patternsLastToken;
            }

            StringToken? variableName = null;

            if (_hasNext && Current.Type == TokenType.Var)
            {
                endToken = Current;
                if (!MoveNext())
                {
                    _errors.Add(ParserError.ExpectedToken(null, TokenType.Mut, TokenType.Identifier));
                    return new UnionTupleVariantPattern(type, variantName, patterns, null, false,
                        new SourceRange(start, endToken.SourceSpan));
                }

                endToken = Current;

                if (Current.Type == TokenType.Mut)
                {
                    isMut = true;
                    MoveNext();
                }

                if (!_hasNext || Current is not StringToken { Type: TokenType.Identifier } found)
                {
                    _errors.Add(ParserError.ExpectedToken(
                        _hasNext ? Current : null,
                        isMut ? [TokenType.Identifier] : [TokenType.Identifier, TokenType.Mut]));
                    variableName = null;

                    // couldn't find identifier, so set isMut to false
                    isMut = false;
                }
                else
                {
                    variableName = found;
                    endToken = variableName;
                }

                MoveNext();
            }

            return new UnionTupleVariantPattern(type, variantName, patterns, variableName, isMut,
                new SourceRange(start, endToken.SourceSpan));
        }

        if (Current.Type == TokenType.LeftBrace)
        {
            var lastToken = Current;
            var (fieldPatterns, fieldsLastToken) = GetCommaSeparatedList(
                TokenType.RightBrace,
                expectedTokens: [TokenType.Underscore, TokenType.Identifier],
                expectExpression: false,
                expectType: false,
                expectPattern: false,
                () =>
                {
                    if (Current.Type == TokenType.Underscore)
                    {
                        var underscore = Current;
                        if (MoveNext() && Current.Type != TokenType.RightBrace)
                        {
                            _errors.Add(ParserError.ExpectedToken(Current, TokenType.RightBrace));
                        }

                        // empty identifier as a hack to return out discard
                        return new FieldPattern(Token.Identifier("", SourceSpan.Default),
                            new DiscardPattern(new SourceRange(underscore.SourceSpan, underscore.SourceSpan)));
                    }

                    if (!ExpectCurrentIdentifier(out var fieldName))
                    {
                        MoveNext();
                        return null;
                    }

                    if (!MoveNext())
                    {
                        return new FieldPattern(fieldName, new VariableDeclarationPattern(fieldName, new SourceRange(fieldName.SourceSpan, fieldName.SourceSpan), false));
                    }

                    IPattern? pattern = null;

                    if (Current.Type == TokenType.Colon)
                    {
                        if (!MoveNext())
                        {
                            _errors.Add(ParserError.ExpectedPattern(null));
                        }
                        else
                        {
                            pattern = GetPattern();
                            if (pattern is null)
                            {
                                MoveNext();
                            }
                        }
                    }
                    else
                    {
                        pattern = new VariableDeclarationPattern(fieldName,
                            new SourceRange(fieldName.SourceSpan, fieldName.SourceSpan), false);
                    }

                    return new FieldPattern(fieldName, pattern);
                });

            if (fieldsLastToken is not null)
            {
                lastToken = fieldsLastToken;
            }

            var discardRemainingFields = fieldPatterns.Any(x => x is { FieldName.StringValue.Length: 0, Pattern: DiscardPattern });

            var newFieldPatterns = fieldPatterns.Where(x => x.FieldName.StringValue.Length > 0)
                .ToArray();

            StringToken? variableName = null;

            if (_hasNext && Current.Type == TokenType.Var)
            {
                lastToken = Current;
                if (!MoveNext())
                {
                    _errors.Add(ParserError.ExpectedToken(null, TokenType.Mut, TokenType.Identifier));
                    return variantName is not null
                        ? new UnionClassVariantPattern(type, variantName, newFieldPatterns, discardRemainingFields,
                            variableName, isMut,
                            new SourceRange(start, lastToken.SourceSpan))
                        : new ClassPattern(type, newFieldPatterns, discardRemainingFields, variableName, isMut,
                            new SourceRange(start, lastToken.SourceSpan));
                }

                if (Current.Type == TokenType.Mut)
                {
                    isMut = true;
                    MoveNext();
                }

                if (!_hasNext || Current is not StringToken { Type: TokenType.Identifier } found)
                {
                    _errors.Add(ParserError.ExpectedToken(
                        _hasNext ? Current : null,
                        isMut ? [TokenType.Identifier] : [TokenType.Identifier, TokenType.Mut]));

                    // couldn't find identifier, so set isMut to false
                    isMut = false;
                }
                else
                {
                    variableName = found;
                    lastToken = variableName;
                }
                MoveNext();
            }

            return variantName is not null
                ? new UnionClassVariantPattern(type, variantName, newFieldPatterns, discardRemainingFields, variableName, isMut,
                    new SourceRange(start, lastToken.SourceSpan))
                : new ClassPattern(type, newFieldPatterns, discardRemainingFields, variableName, isMut,
                    new SourceRange(start, lastToken.SourceSpan));
        }

        if (variantName is not null)
        {
            return new UnionVariantPattern(type, variantName, null, false, new SourceRange(start, variantName.SourceSpan));
        }

        return new TypePattern(type, null, false, type.SourceRange);
    }

    private ValueAccessorExpression GetLiteralExpression()
    {
        if (Current is StringToken { Type: TokenType.CharLiteral, StringValue: var stringValue } charToken)
        {
            if (stringValue.Length > 1 && !stringValue.StartsWith('\\'))
            {
                _errors.Add(ParserError.CharLiteralTooLong(charToken));
            }
            if (stringValue.StartsWith('\\') && stringValue.Length > 2)
            {
                _errors.Add(ParserError.CharLiteralTooLong(charToken));
            }
            if (stringValue.Length == 0)
            {
                _errors.Add(ParserError.EmptyCharLiteral(charToken));
            }
        }

        var expression = new ValueAccessorExpression(new ValueAccessor(ValueAccessType.Literal, Current, null, [], false));

        MoveNext();

        return expression;
    }

    /// <summary>
    ///     Get a comma separated list of items.
    ///     Expects Current to be the opening token.
    ///     tryGetNext will be performed on the second token.
    ///     Current will be left on token after the terminator.
    /// </summary>
    /// <param name="terminator"></param>
    /// <param name="expectPattern"></param>
    /// <param name="tryGetNext"></param>
    /// <param name="expectedTokens"></param>
    /// <param name="expectExpression"></param>
    /// <param name="expectType"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    /// <exception cref="InvalidOperationException"></exception>
    private (List<T> items, Token? lastToken) GetCommaSeparatedList<T>(
        TokenType terminator,
        HashSet<TokenType> expectedTokens,
        bool expectExpression,
        bool expectType,
        bool expectPattern,
        Func<T?> tryGetNext)
    {
        var expectCount = (expectedTokens.Count != 0 ? 1 : 0)
            + (expectExpression ? 1 : 0)
            + (expectType ? 1 : 0)
            + (expectPattern ? 1 : 0);

        if (expectCount != 1)
        {
            throw new InvalidOperationException("Expected only one expect item");
        }

        if (!MoveNext())
        {
            LogError(null, expectTerminator: true);
            return ([], null);
        }

        var items = new List<T>();
        while (true)
        {
            if (Current.Type == terminator)
            {
                break;
            }

            if (items.Count > 0)
            {
                if (Current.Type != TokenType.Comma)
                {
                    _errors.Add(ParserError.ExpectedToken(Current, TokenType.Comma, terminator));
                }
                else if (!MoveNext())
                {
                    LogError(null, expectTerminator: true);
                    break;
                }
            }

            while (_hasNext && Current.Type == TokenType.Comma)
            {
                LogError(Current, expectTerminator: true);
                MoveNext();
            }

            if (!_hasNext)
            {
                LogError(null, expectTerminator: true);
                break;
            }

            if (Current.Type == terminator)
            {
                break;
            }

            var next = tryGetNext();

            if (next is not null)
            {
                items.Add(next);
            }

            if (!_hasNext)
            {
                IReadOnlyList<TokenType> tokens = next is null ? [terminator] : [TokenType.Comma, terminator];
                _errors.Add(ParserError.ExpectedToken(null, tokens));
                break;
            }
        }

        var lastToken = _hasNext ? Current : _lastToken.NotNull();

        MoveNext();

        return (items, lastToken);

        void LogError(Token? current, bool expectTerminator)
        {
            if (expectedTokens.Count != 0)
            {
                _errors.Add(expectTerminator
                    ? ParserError.ExpectedToken(current, [.. expectedTokens, terminator])
                    : ParserError.ExpectedToken(current, [.. expectedTokens]));
            }
            else if (expectExpression)
            {
                _errors.Add(expectTerminator
                    ? ParserError.ExpectedTokenOrExpression(current, terminator)
                    : ParserError.ExpectedExpression(current));
            }
            else if (expectType)
            {
                _errors.Add(expectTerminator
                    ? ParserError.ExpectedTypeOrToken(current, terminator)
                    : ParserError.ExpectedType(current));
            }
            else if (expectPattern)
            {
                _errors.Add(expectTerminator
                    ? ParserError.ExpectedPatternOrToken(current, terminator)
                    : ParserError.ExpectedPattern(current));
            }
        }
    }

    private IExpression? GetVariableAccess()
    {
        var isGlobalModulePath = false;
        if (Current.Type == TokenType.TripleColon)
        {
            isGlobalModulePath = true;
            if (!MoveNext())
            {
                _errors.Add(ParserError.ExpectedToken(null, TokenType.Identifier));
                return null;
            }
        }

        if (Current.Type == TokenType.Todo)
        {
            if (isGlobalModulePath)
            {
                _errors.Add(ParserError.ExpectedToken(Current, TokenType.Identifier));
            }

            var todo = Current;

            MoveNext();

            return new ValueAccessorExpression(new ValueAccessor(ValueAccessType.Variable, todo, null, [], false));
        }

        if (!ExpectCurrentIdentifier(out var variableToken))
        {
            return null;
        }

        if (!MoveNext())
        {
            return new ValueAccessorExpression(new ValueAccessor(ValueAccessType.Variable, variableToken, null, [], isGlobalModulePath));
        }

        if (Current.Type == TokenType.Turbofish)
        {
            return new ValueAccessorExpression(new ValueAccessor(ValueAccessType.Variable, variableToken, GetTypeArguments(), [], isGlobalModulePath));
        }

        if (Current.Type != TokenType.TripleColon)
        {
            return new ValueAccessorExpression(new ValueAccessor(ValueAccessType.Variable, variableToken, null, [], isGlobalModulePath));
        }

        var identifiers = new List<StringToken> { variableToken.NotNull() };

        if (!ExpectNextIdentifier(out var nextIdentifier))
        {
            return null;
        }
        identifiers.Add(nextIdentifier);

        while (MoveNext() && Current.Type == TokenType.TripleColon)
        {
            if (!ExpectNextIdentifier(out nextIdentifier))
            {
                return new ValueAccessorExpression(
                    new ValueAccessor(
                        ValueAccessType.Variable,
                        identifiers[^1],
                        null,
                        [.. identifiers[..^1]],
                        isGlobalModulePath
                    )
                );
            }
            identifiers.Add(nextIdentifier);
        }

        IReadOnlyList<ITypeIdentifier>? typeArguments = null;
        Token lastToken = identifiers[^1];
        if (_hasNext && Current.Type == TokenType.Turbofish)
        {
            typeArguments = GetTypeArguments(out var innerLastToken);
            if (innerLastToken is not null)
            {
                lastToken = innerLastToken;
            }
        }

        return new ValueAccessorExpression(
            new ValueAccessor(
                ValueAccessType.Variable,
                identifiers[^1],
                typeArguments,
                identifiers[..^1],
                isGlobalModulePath)
        );
    }

    private StaticMemberAccessExpression? GetStaticMemberAccess(
        IExpression? previousExpression)
    {
        if (previousExpression is null)
        {
            _errors.Add(ParserError.ExpectedExpression(Current));
            MoveNext();

            return null;
        }

        ITypeIdentifier type;

        if (previousExpression is TypeIdentifierExpression(var typeIdentifier))
        {
            type = typeIdentifier;
        }
        else if (previousExpression is ValueAccessorExpression
        {
            ValueAccessor:
            {
                AccessType: ValueAccessType.Variable,
                Token: StringToken token,
                TypeArguments: var typeArguments,
                ModulePath: var modulePath,
                ModulePathIsGlobal: var modulePathIsGlobal
            }
        })
        {
            type = new NamedTypeIdentifier(token, typeArguments ?? [], null, modulePath, modulePathIsGlobal, previousExpression.SourceRange);
        }
        else
        {
            throw new UnreachableException(previousExpression.GetType().ToString());
        }


        ExpectNextIdentifier(out var memberName);

        IReadOnlyList<ITypeIdentifier>? memberTypeArguments = null;
        if (MoveNext() && Current.Type == TokenType.Turbofish)
        {
            memberTypeArguments = GetTypeArguments();
        }

        return new StaticMemberAccessExpression(new StaticMemberAccess(type, memberName, memberTypeArguments));
    }

    private IReadOnlyList<ITypeIdentifier> GetTypeArguments()
    {
        return GetTypeArguments(out _);
    }

    private IReadOnlyList<ITypeIdentifier> GetTypeArguments(out Token? lastToken)
    {
        var (typeArguments, innerLastToken) = GetCommaSeparatedList(TokenType.RightAngleBracket,
            [],
            expectExpression: false,
            expectType: true,
            expectPattern: false,
            () =>
            {
                if (!ExpectCurrentTypeIdentifier(out var typeIdentifier))
                {
                    MoveNext();
                }

                return typeIdentifier;
            });

        lastToken = innerLastToken;

        return typeArguments;
    }

    private MemberAccessExpression? GetMemberAccess(IExpression? previousExpression)
    {
        if (previousExpression is null)
        {
            _errors.Add(ParserError.ExpectedExpression(Current));
            MoveNext();
            return null;
        }

        ExpectNextIdentifier(out var memberName);

        IReadOnlyList<ITypeIdentifier>? typeArguments = null;
        if (MoveNext() && Current.Type == TokenType.Turbofish)
        {
            typeArguments = GetTypeArguments();
        }

        return new MemberAccessExpression(new MemberAccess(new ExpressionValue(previousExpression), memberName, typeArguments));
    }

    private IExpression? GetInitializer()
    {
        var newToken = Current;
        if (!ExpectNextNamedTypeIdentifier(out var type))
        {
            MoveNext();
            return null;
        }

        if (!_hasNext)
        {
            _errors.Add(ParserError.ExpectedToken(null, TokenType.LeftBrace, TokenType.DoubleColon));
            return new ObjectInitializerExpression(new ObjectInitializer(type, []), type.SourceRange with { Start = newToken.SourceSpan });
        }

        return Current.Type switch
        {
            TokenType.LeftBrace => GetObjectInitializer(type),
            TokenType.DoubleColon => GetUnionClassVariantInitializer(type, newToken),
            _ => DefaultCase()
        };

        IExpression? DefaultCase()
        {
            _errors.Add(ParserError.ExpectedToken(Current, TokenType.LeftBrace, TokenType.DoubleColon));
            return new ObjectInitializerExpression(new ObjectInitializer(type, []), type.SourceRange with { Start = newToken.SourceSpan });
        }
    }

    private GrabExpression? GetGrab()
    {
        var start = Current.SourceSpan;
        var end = Current.SourceSpan;

        IExpression? value = null;

        if (ExpectNextExpression(out value))
        {
            end = value.SourceRange.End;
        }

        return new GrabExpression(value is null ? null : new ExpressionValue(value), new SourceRange(start, end));
    }

    private UnionClassVariantInitializerExpression? GetUnionClassVariantInitializer(
        NamedTypeIdentifier type, Token newToken)
    {
        if (!ExpectNextIdentifier(out var variantName))
        {
            return null;
        }

        if (!ExpectNextToken(TokenType.LeftBrace))
        {
            return new UnionClassVariantInitializerExpression(
                new UnionClassVariantInitializer(type, variantName, []),
                new SourceRange(newToken.SourceSpan, variantName.SourceSpan));
        }

        var leftBrace = Current;

        var (fieldInitializers, lastToken) = GetFieldInitializers();

        return new UnionClassVariantInitializerExpression(
            new UnionClassVariantInitializer(type, variantName, fieldInitializers),
            type.SourceRange with { End = lastToken?.SourceSpan ?? leftBrace.SourceSpan });
    }

    private (List<FieldInitializer> fieldInitializers, Token? lastToken) GetFieldInitializers()
    {
        return GetCommaSeparatedList(
            TokenType.RightBrace,
            expectedTokens: [TokenType.Identifier],
            expectExpression: false,
            expectType: false,
            expectPattern: false,
            () =>
            {
                if (!ExpectCurrentIdentifier(out var fieldName))
                {
                    MoveNext();
                    return null;
                }

                if (!ExpectNextToken(TokenType.Equals))
                {
                    return new FieldInitializer(fieldName, null);
                }

                ExpectNextExpression(out var fieldValue);

                return new FieldInitializer(fieldName, fieldValue is null ? null : new ExpressionValue(fieldValue));
            });
    }

    private ObjectInitializerExpression GetObjectInitializer(NamedTypeIdentifier type)
    {
        var firstToken = Current;
        var (fieldInitializers, lastToken) = GetFieldInitializers();
        return new ObjectInitializerExpression(new ObjectInitializer(type, fieldInitializers),
            type.SourceRange with { End = lastToken?.SourceSpan ?? firstToken.SourceSpan });
    }

    private MethodReturnExpression GetMethodReturn()
    {
        var start = Current.SourceSpan;
        var valueExpression = MoveNext()
            ? PopExpression()
            : null;

        return new MethodReturnExpression(new MethodReturn(valueExpression is null ? null : new ExpressionValue(valueExpression)),
            new SourceRange(start, valueExpression?.SourceRange.End ?? start));
    }

    private IExpression? PopExpression(uint? currentBindingStrength = null)
    {
        return PopExpression(out _, currentBindingStrength);
    }

    /// <summary>
    ///     Pops the next expression.
    ///     Expects Current to be on the first token of the expression
    /// </summary>
    /// <param name="consumedToken">Whether pop expression consumed a token or not</param>
    /// <param name="currentBindingStrength">Binding strength of the current expression</param>
    /// <returns></returns>
    private IExpression? PopExpression(out bool consumedToken, uint? currentBindingStrength = null)
    {
        IExpression? previousExpression = null;
        var keepBinding = true;
        consumedToken = false;

        while (keepBinding && Current.Type != TokenType.Semicolon)
        {
            previousExpression = MatchTokenToExpression(previousExpression, out consumedToken);

            keepBinding = _hasNext
                          && TryGetBindingStrength(Current, out var bindingStrength)
                          && (!TryGetUnaryOperatorType(Current.Type, out var unaryOperatorType) ||
                              !unaryOperatorType.Value.IsPrefix()
                              || TryGetBinaryOperatorType(Current.Type, out _))
                          && bindingStrength.Min() > (currentBindingStrength ?? 0);
        }

        return previousExpression;
    }

    private MethodCallExpression GetMethodCall(IExpression method)
    {
        var leftParenthesis = Current;
        var (argumentList, lastToken) = GetCommaSeparatedList(
            TokenType.RightParenthesis,
            expectedTokens: [],
            expectExpression: true,
            expectType: false,
            expectPattern: false,
            () =>
            {
                var expression = PopExpression(out var consumedToken);
                if (!consumedToken)
                {
                    MoveNext();
                }

                return expression;
            });

        return new MethodCallExpression(new MethodCall(new ExpressionValue(method), [..argumentList.Select(x => new ExpressionValue(x))]),
            method.SourceRange with { End = lastToken?.SourceSpan ?? leftParenthesis.SourceSpan });
    }

    record MaybeExpression(IExpression? Expression);

    private ForExpression? GetFor()
    {
        var start = Current.SourceSpan;
        if (!ExpectNextToken(TokenType.LeftParenthesis))
        {
            MoveNext();
            return null;
        }

        var end = Current.SourceSpan;

        if (!MoveNext())
        {
            _errors.Add(ParserError.ExpectedTokenOrExpression(null, TokenType.Semicolon, TokenType.RightParenthesis));
            return new ForExpression(null, null, null, null, new SourceRange(start, end));
        }

        var expressions = new List<MaybeExpression>();
        Token? last = null;

        var foundExpression = false;

        while (_hasNext)
        {
            if (Current.Type == TokenType.Semicolon)
            {
                if (!foundExpression)
                {
                    expressions.Add(new MaybeExpression(null));
                }
                foundExpression = false;
                last = Current;

                if (!MoveNext())
                {
                    _errors.Add(ParserError.ExpectedTokenOrExpression(null, TokenType.Semicolon, TokenType.RightParenthesis));
                }
                continue;
            }

            if (Current.Type == TokenType.RightParenthesis)
            {
                expressions.Add(new MaybeExpression(null));
                last = Current;
                MoveNext();
                break;
            }

            if (PopExpression() is { } expression)
            {
                foundExpression = true;
                expressions.Add(new MaybeExpression(expression));
            }

            if (!_hasNext)
            {
                _errors.Add(ParserError.ExpectedTokenOrExpression(null, TokenType.Semicolon, TokenType.RightParenthesis));
                break;
            }

            if (Current.Type == TokenType.RightParenthesis)
            {
                last = Current;
                MoveNext();
                break;
            }
        }

        if (last is not null)
        {
            end = last.SourceSpan;
        }

        if (expressions.Count != 3)
        {
            _errors.Add(ParserError.ForLoopIncorrectNumberOfExpressions(expressions.Count, new SourceRange(start, end)));
        }

        IExpression? body = null;

        if (!_hasNext)
        {
            _errors.Add(ParserError.ExpectedExpression(null));
        }
        else
        {
            body = PopExpression();
        }

        return new ForExpression(
            expressions.FirstOrDefault()?.Expression is { } x ? new ExpressionValue(x) : null,
            expressions.Skip(1).FirstOrDefault()?.Expression is { } y ? new ExpressionValue(y) : null,
            expressions.Skip(2).FirstOrDefault()?.Expression is { } z ? new ExpressionValue(z) : null,
            body is null ? null : new ExpressionValue(body),
            new SourceRange(start, end));
    }

    private WhileExpression? GetWhile()
    {
        var start = Current.SourceSpan;
        if (!ExpectNextToken(TokenType.LeftParenthesis))
        {
            MoveNext();
            return null;
        }

        if (!ExpectNextExpression(out var checkExpression))
        {
            MoveNext();
            return null;
        }

        if (!ExpectCurrentToken(TokenType.RightParenthesis))
        {
            return new WhileExpression(new ExpressionValue(checkExpression), null, checkExpression.SourceRange with { Start = start });
        }

        var rightParenthesis = Current;

        if (!ExpectNextExpression(out var body))
        {
            return new WhileExpression(new ExpressionValue(checkExpression), null, new SourceRange(start, rightParenthesis.SourceSpan));
        }

        return new(new ExpressionValue(checkExpression), new ExpressionValue(body), body.SourceRange with { Start = start });
    }

    private IfExpressionExpression? GetIfExpression()
    {
        var start = Current.SourceSpan;
        if (!ExpectNextToken(TokenType.LeftParenthesis))
        {
            MoveNext();
            return null;
        }

        if (!ExpectNextExpression(out var checkExpression))
        {
            MoveNext();
            return null;
        }

        if (!ExpectCurrentToken(TokenType.RightParenthesis))
        {
            return new IfExpressionExpression(new IfExpression(
                new ExpressionValue(checkExpression), null, [], null), checkExpression.SourceRange with { Start = start });
        }

        var rightParenthesis = Current;

        if (!ExpectNextExpression(out var body))
        {
            return new IfExpressionExpression(new IfExpression(
                new ExpressionValue(checkExpression), null, [], null), new SourceRange(start, rightParenthesis.SourceSpan));
        }

        var elseIfs = new List<ElseIf>();
        IExpression? elseBody = null;

        while (_hasNext && Current.Type == TokenType.Else)
        {
            if (elseBody is not null)
            {
                _errors.Add(ParserError.ExpectedExpression(Current));
            }

            // pop the "else" token off
            if (!MoveNext())
            {
                _errors.Add(ParserError.ExpectedTokenOrExpression(null, TokenType.If));
                break;
            }

            if (Current.Type == TokenType.If)
            {
                if (!ExpectNextToken(TokenType.LeftParenthesis)
                    || !ExpectNextExpression(out var elseIfCheckExpression)
                    || !ExpectCurrentToken(TokenType.RightParenthesis))
                {
                    MoveNext();
                    break;
                }

                ExpectNextExpression(out var elseIfBody);

                elseIfs.Add(new ElseIf(new ExpressionValue(elseIfCheckExpression), elseIfBody is null ? null : new ExpressionValue(elseIfBody)));
            }
            else
            {
                var current = Current;
                elseBody = PopExpression();

                if (elseBody is null)
                {
                    _errors.Add(ParserError.ExpectedExpression(current));
                }

                break;
            }
        }

        return new IfExpressionExpression(new IfExpression(
                new ExpressionValue(checkExpression),
                new ExpressionValue(body),
                elseIfs,
                elseBody is null ? null : new ExpressionValue(elseBody)),
            new SourceRange(start,
                elseBody?.SourceRange.End ?? elseIfs.LastOrDefault()?.Body?.SourceRange.End ?? body.SourceRange.End));
    }

    private BlockExpression GetBlockExpression()
    {
        var scope = GetScope(TokenType.RightBrace, [Scope.ScopeType.Expression, Scope.ScopeType.Function, Scope.ScopeType.ModuleImport]);

        return new BlockExpression(new Block([..scope.Expressions.Select(x => new ExpressionValue(x))], scope.Functions, scope.ModuleImports), scope.SourceRange);
    }

    private BreakExpression GetBreak()
    {
        var start = Current.SourceSpan;

        MoveNext();

        return new BreakExpression(new SourceRange(start, start));
    }

    private ContinueExpression GetContinue()
    {
        var start = Current.SourceSpan;

        MoveNext();

        return new ContinueExpression(new SourceRange(start, start));
    }

    private VariableDeclarationExpression? GetVariableDeclaration()
    {
        var start = Current.SourceSpan;
        if (!MoveNext())
        {
            _errors.Add(ParserError.ExpectedToken(null, TokenType.Mut, TokenType.Identifier));
            return null;
        }

        MutabilityModifier? mutabilityModifier = null;

        if (Current.Type == TokenType.Mut)
        {
            mutabilityModifier = new MutabilityModifier(Current);

            if (!ExpectNextToken(TokenType.Identifier))
            {
                return null;
            }
        }

        if (!ExpectCurrentIdentifier(out var identifier, []))
        {
            return null;
        }

        if (!MoveNext())
        {
            return new VariableDeclarationExpression(
                new VariableDeclaration(identifier, mutabilityModifier, null, null),
                new SourceRange(start, identifier.SourceSpan));
        }

        ITypeIdentifier? type = null;
        IExpression? valueExpression = null;
        var lastTokenSpan = identifier.SourceSpan;

        if (Current.Type == TokenType.Colon)
        {
            lastTokenSpan = Current.SourceSpan;
            if (ExpectNextTypeIdentifier(out type))
            {
                lastTokenSpan = type.SourceRange.End;
            }
        }

        if (_hasNext && Current.Type == TokenType.Equals)
        {
            lastTokenSpan = Current.SourceSpan;
            if (!ExpectNextExpression(out valueExpression))
            {
                return new VariableDeclarationExpression(new VariableDeclaration(identifier, mutabilityModifier,
                    type, null), new SourceRange(start, lastTokenSpan));
            }

            lastTokenSpan = valueExpression.SourceRange.End;
        }

        return new VariableDeclarationExpression(new VariableDeclaration(identifier, mutabilityModifier, type,
            valueExpression is null ? null : new ExpressionValue(valueExpression)), new SourceRange(start, lastTokenSpan));
    }

    private UnaryOperatorExpression GetUnaryOperatorExpression(
        IExpression? operand,
        Token operatorToken,
        UnaryOperatorType operatorType)
    {
        if (operatorType.IsPrefix())
        {
            if (!ExpectNextExpression(GetUnaryOperatorBindingStrength(operatorType), out operand))
            {
                return new UnaryOperatorExpression(new UnaryOperator(operatorType, null, operatorToken));
            }
        }
        else
        {
            if (operand is null)
            {
                _errors.Add(ParserError.ExpectedExpression(Current));
            }

            MoveNext();
        }

        return new UnaryOperatorExpression(new UnaryOperator(operatorType, operand is null ? null : new ExpressionValue(operand), operatorToken));
    }

    private BinaryOperatorExpression? GetBinaryOperatorExpression(
        IExpression? leftOperand,
        BinaryOperatorType operatorType)
    {
        if (leftOperand is null)
        {
            _errors.Add(ParserError.ExpectedExpression(Current));
            MoveNext();
            return null;
        }

        var operatorToken = Current;
        if (!TryGetBindingStrength(operatorToken, out var bindingStrength))
        {
            throw new UnreachableException("All operators have a binding strength");
        }

        if (!ExpectNextExpression(bindingStrength.Min(), out var right))
        {
            return new BinaryOperatorExpression(
                new BinaryOperator(operatorType, new ExpressionValue(leftOperand), null, operatorToken));
        }

        return new BinaryOperatorExpression(new BinaryOperator(operatorType, new ExpressionValue(leftOperand), new ExpressionValue(right), operatorToken));
    }

    private static bool TryGetBindingStrength(Token token, out IReadOnlyList<uint> bindingStrengths)
    {
        bindingStrengths = token.Type switch
        {
            _ when TryGetUnaryOperatorType(token.Type, out var unaryOperatorType)
                && TryGetBinaryOperatorType(token.Type, out var binaryOperatorType) =>
                [GetUnaryOperatorBindingStrength(unaryOperatorType.Value), GetBinaryOperatorBindingStrength(binaryOperatorType.Value)],
            _ when TryGetUnaryOperatorType(token.Type, out var unaryOperatorType) => [GetUnaryOperatorBindingStrength(
                unaryOperatorType.Value)],
            _ when TryGetBinaryOperatorType(token.Type, out var binaryOperatorType) => [GetBinaryOperatorBindingStrength(
                binaryOperatorType.Value)],
            TokenType.LeftParenthesis => [10],
            TokenType.Dot => [12],
            TokenType.DoubleColon => [13],
            TokenType.Matches => [3],
            TokenType.LeftSquareBracket => [9],
            _ => []
        };

        return bindingStrengths.Count > 0;
    }

    private static bool TryGetUnaryOperatorType(TokenType type, [NotNullWhen(true)] out UnaryOperatorType? operatorType)
    {
        operatorType = type switch
        {
            TokenType.QuestionMark => UnaryOperatorType.FallOut,
            TokenType.Bang => UnaryOperatorType.Not,
            TokenType.Dash => UnaryOperatorType.Negate,
            TokenType.DoubleDash => UnaryOperatorType.Decrement,
            TokenType.DoublePlus => UnaryOperatorType.Increment,
            _ => null
        };

        return operatorType.HasValue;
    }

    private static bool TryGetBinaryOperatorType(TokenType type,
        [NotNullWhen(true)] out BinaryOperatorType? operatorType)
    {
        operatorType = type switch
        {
            TokenType.RightAngleBracket => BinaryOperatorType.GreaterThan,
            TokenType.RightAngleBracketEquals => BinaryOperatorType.GreaterThanOrEqual,
            TokenType.LeftAngleBracket => BinaryOperatorType.LessThan,
            TokenType.LeftAngleBracketEquals => BinaryOperatorType.LessThanOrEqual,
            TokenType.Star => BinaryOperatorType.Multiply,
            TokenType.ForwardSlash => BinaryOperatorType.Divide,
            TokenType.Plus => BinaryOperatorType.Plus,
            TokenType.Dash => BinaryOperatorType.Minus,
            TokenType.DoubleEquals => BinaryOperatorType.EqualityCheck,
            TokenType.NotEquals => BinaryOperatorType.NegativeEqualityCheck,
            TokenType.Equals => BinaryOperatorType.ValueAssignment,
            TokenType.DoubleAmpersand => BinaryOperatorType.BooleanAnd,
            TokenType.DoubleBar => BinaryOperatorType.BooleanOr,
            TokenType.Percent => BinaryOperatorType.Modulo,
            _ => null
        };

        return operatorType.HasValue;
    }

    private static uint GetBinaryOperatorBindingStrength(BinaryOperatorType operatorType)
    {
        return operatorType switch
        {
            BinaryOperatorType.Multiply => 7,
            BinaryOperatorType.Divide => 7,
            BinaryOperatorType.Plus => 6,
            BinaryOperatorType.Minus => 6,
            BinaryOperatorType.Modulo => 8,
            BinaryOperatorType.GreaterThan => 5,
            BinaryOperatorType.GreaterThanOrEqual => 5,
            BinaryOperatorType.LessThan => 5,
            BinaryOperatorType.LessThanOrEqual => 5,
            BinaryOperatorType.EqualityCheck => 4,
            BinaryOperatorType.NegativeEqualityCheck => 4,
            BinaryOperatorType.BooleanAnd => 2,
            BinaryOperatorType.BooleanOr => 2,
            BinaryOperatorType.ValueAssignment => 1,
            _ => throw new InvalidEnumArgumentException(nameof(operatorType), (int)operatorType,
                typeof(BinaryOperatorType))
        };
    }

    private static uint GetUnaryOperatorBindingStrength(UnaryOperatorType operatorType)
    {
        return operatorType switch
        {
            UnaryOperatorType.FallOut => 11,
            UnaryOperatorType.Increment => 11,
            UnaryOperatorType.Decrement => 11,
            UnaryOperatorType.Negate => 8,
            UnaryOperatorType.Not => 8,
            _ => throw new InvalidEnumArgumentException(nameof(operatorType), (int)operatorType,
                typeof(UnaryOperatorType))
        };
    }

    public record ParseResult(LangModule ParsedModule, IReadOnlyList<ParserError> Errors);

    public class Scope
    {
        public enum ScopeType
        {
            Expression,
            Function,
            TypeDefinition,
            ModuleImport,
            AttributeDefinition
        }

        public required List<IExpression> Expressions { get; init; }
        public required IReadOnlyList<LangFunction> Functions { get; init; }
        public required IReadOnlyList<ModuleImport> ModuleImports { get; init; }
        public required IReadOnlyList<ProgramClass> Classes { get; init; }
        public required IReadOnlyList<ClassField> Fields { get; init; }
        public required IReadOnlyList<ProgramUnion> Unions { get; init; }
        public required IReadOnlyList<IProgramUnionVariant> Variants { get; init; }
        public required IReadOnlyList<AttributeDefinition> AttributeDefinitions { get; init; }
        public required SourceRange SourceRange { get; init; }
    }
}
