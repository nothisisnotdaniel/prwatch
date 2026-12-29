using System.Reflection;
using System.Reflection.Emit;

namespace PRWatch.Tests;

/// <summary>Follows the compiled code of a set of types: every method they can reach inside
/// <paramref name="own"/> assemblies, through calls, delegates, lambdas, async bodies, static constructors, virtual
/// and interface calls and the properties the JSON serializer reads. For each member it asks
/// <paramref name="forbidden"/>; code behind a type <paramref name="stop"/> names is not followed (it gets the
/// member's type and the type whose code uses it).</summary>
internal sealed class CodeWalk
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
        | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly OpCode[] OneByte = new OpCode[256];

    private static readonly OpCode[] TwoByte = new OpCode[256];

    private readonly HashSet<Assembly> own;

    private readonly Func<Type, Type?, bool> stop;

    private readonly Func<MemberInfo, string?> forbidden;

    private readonly HashSet<MethodBase> methods = [];

    private readonly HashSet<Type> types = [];

    private readonly Queue<MethodBase> queue = new();

    private readonly SortedSet<string> findings = new(StringComparer.Ordinal);

    static CodeWalk()
    {
        foreach (FieldInfo field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            OpCode code = (OpCode)field.GetValue(null)!;
            ushort value = (ushort)code.Value;
            if (code.Size == 1)
            {
                OneByte[value] = code;
            }
            else
            {
                TwoByte[value & 0xFF] = code;
            }
        }
    }

    public CodeWalk(IEnumerable<Assembly> own, Func<Type, Type?, bool> stop, Func<MemberInfo, string?> forbidden)
    {
        this.own = [.. own];
        this.stop = stop;
        this.forbidden = forbidden;
    }

    /// <summary>What was found: <c>&lt;type&gt;.&lt;method&gt; uses &lt;what&gt;</c>.</summary>
    public IReadOnlyCollection<string> Findings => findings;

    /// <summary>Every followed method as <c>&lt;type&gt;.&lt;method&gt;</c>.</summary>
    public IReadOnlySet<string> Reached => methods.Select(Name).ToHashSet(StringComparer.Ordinal);

    public void Run(IEnumerable<Type> roots)
    {
        foreach (Type root in roots)
        {
            types.Add(root);
            foreach (MethodBase method in Members(root))
            {
                Follow(method);
            }
        }

        while (queue.TryDequeue(out MethodBase? method))
        {
            Read(method);
        }
    }

    private static IEnumerable<MethodBase> Members(Type type)
    {
        return [.. type.GetMethods(Declared), .. type.GetConstructors(Declared)];
    }

    private static string Name(MethodBase method)
    {
        return method.DeclaringType?.FullName + "." + method.Name;
    }

    private void Read(MethodBase method)
    {
        Use(method, method);
        if (method.GetMethodBody() is not { } body)
        {
            return;
        }

        foreach (LocalVariableInfo local in body.LocalVariables)
        {
            Use(local.LocalType, method);
        }

        foreach (ExceptionHandlingClause clause in body.ExceptionHandlingClauses)
        {
            if (clause.Flags == ExceptionHandlingClauseOptions.Clause && clause.CatchType is { } caught)
            {
                Use(caught, method);
            }
        }

        byte[] il = body.GetILAsByteArray()!;
        Type[]? typeArguments = method.DeclaringType is { IsGenericType: true } declaring
            ? declaring.GetGenericArguments()
            : null;
        Type[]? methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        int at = 0;
        while (at < il.Length)
        {
            OpCode code = il[at] == 0xFE ? TwoByte[il[at + 1]] : OneByte[il[at]];
            at += code.Size;
            switch (code.OperandType)
            {
                case OperandType.InlineMethod:
                case OperandType.InlineField:
                case OperandType.InlineType:
                case OperandType.InlineTok:
                    Use(method.Module.ResolveMember(BitConverter.ToInt32(il, at), typeArguments, methodArguments)!,
                        method);
                    break;
                case OperandType.InlineSig:
                    findings.Add(Name(method) + " uses a function pointer");
                    break;
            }

            at += code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(il, at)),
                _ => 4,
            };
        }
    }

    private void Use(MemberInfo member, MethodBase user)
    {
        switch (member)
        {
            case Type type:
                UseType(type, user);
                break;
            case FieldInfo field:
                if (Check(field, field.DeclaringType, user))
                {
                    UseType(field.DeclaringType!, user);
                    UseType(field.FieldType, user);
                }

                break;
            case MethodBase method:
                UseMethod(method, user);
                break;
        }
    }

    private void UseMethod(MethodBase method, MethodBase user)
    {
        if (!Check(method, method.DeclaringType, user))
        {
            return;
        }

        if (method.DeclaringType is { } declaring)
        {
            UseType(declaring, user);
        }

        foreach (ParameterInfo parameter in method.GetParameters())
        {
            UseType(parameter.ParameterType, user);
        }

        if (method is MethodInfo info)
        {
            UseType(info.ReturnType, user);
        }

        if (method.IsGenericMethod)
        {
            foreach (Type argument in method.GetGenericArguments())
            {
                UseType(argument, user);
            }
        }

        if (!own.Contains(method.Module.Assembly))
        {
            return;
        }

        if (method.IsVirtual && !method.IsFinal && method.DeclaringType is { IsSealed: false } based)
        {
            foreach (Type type in own.SelectMany(assembly => assembly.GetTypes()).Where(type => IsA(type, based)))
            {
                UseType(type, user);
            }
        }

        Follow(method.Module.ResolveMethod(method.MetadataToken)!);
    }

    private static bool IsA(Type type, Type based)
    {
        return type != based && !type.IsInterface
            && (based.IsGenericType
                ? type.GetInterfaces().Any(item => item.IsGenericType
                    && item.GetGenericTypeDefinition() == based.GetGenericTypeDefinition())
                : based.IsAssignableFrom(type));
    }

    /// <summary>Checks the type; one of the own assemblies also brings its static constructor, its properties and
    /// its virtual methods (an async body is one).</summary>
    private void UseType(Type type, MethodBase user)
    {
        while (type.HasElementType)
        {
            type = type.GetElementType()!;
        }

        if (type.IsGenericParameter)
        {
            return;
        }

        foreach (Type argument in type.GetGenericArguments())
        {
            if (!argument.IsGenericParameter)
            {
                UseType(argument, user);
            }
        }

        if (!Check(type, type, user) || !own.Contains(type.Assembly))
        {
            return;
        }

        Type definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        if (!types.Add(definition))
        {
            return;
        }

        if (definition.BaseType is { } parent)
        {
            UseType(parent, user);
        }

        foreach (MethodBase method in Members(definition).Where(method => method.IsVirtual || method.IsSpecialName))
        {
            // Constructors are special names too: only the static one runs without being called.
            if (method is MethodInfo || method.IsStatic)
            {
                Follow(method);
            }
        }
    }

    /// <summary>False when the member is forbidden (then it is reported) or behind a stop: neither is
    /// followed.</summary>
    private bool Check(MemberInfo member, Type? type, MethodBase user)
    {
        if (type is not null && stop(type, user.DeclaringType))
        {
            return false;
        }

        if (forbidden(member) is not { } what)
        {
            return true;
        }

        findings.Add(Name(user) + " uses " + what);
        return false;
    }

    private void Follow(MethodBase method)
    {
        if (methods.Add(method))
        {
            queue.Enqueue(method);
        }
    }
}
