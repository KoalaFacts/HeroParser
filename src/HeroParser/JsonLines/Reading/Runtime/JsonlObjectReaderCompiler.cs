using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HeroParser.JsonLines.Reading.Binders;

namespace HeroParser.JsonLines.Reading.Runtime;

/// <summary>
/// Compiles the method that reads the members of a record.
/// </summary>
/// <remarks>
/// The method expects the members in declared order and compares each name with a constant. On any other name it
/// looks the member up and continues in declared order from there. It returns false for everything that the cursor
/// does not accept.
/// </remarks>
[RequiresDynamicCode("Compiles a method at run time.")]
internal sealed class JsonlObjectReaderCompiler<TRecord>
{
    /// <summary>The highest number of members for which the method can tell which ones were read.</summary>
    public const int MAX_TRACKED_MEMBERS = 64;

    private const BindingFlags INSTANCE_MEMBERS = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private readonly IReadOnlyList<JsonlReadMember> members;
    private readonly ConstructorInfo? constructor;
    private readonly bool declineUnknown;
    private readonly DynamicMethod method;
    private readonly ILGenerator il;
    private readonly LocalBuilder record;
    private readonly LocalBuilder seen;
    private readonly LocalBuilder next;
    private readonly LocalBuilder[] values;
    private readonly Label[] readLabels;
    private readonly Label lookUp;
    private readonly Label end;
    private readonly Label decline;

    /// <summary>Prepares the method.</summary>
    /// <param name="members">The members to read.</param>
    /// <param name="constructor">The constructor that takes member values, or null to create an empty record first.</param>
    /// <param name="declineUnknown">Whether the serializer must read lines with other names.</param>
    public JsonlObjectReaderCompiler(IReadOnlyList<JsonlReadMember> members, ConstructorInfo? constructor, bool declineUnknown)
    {
        this.members = members;
        this.constructor = constructor;
        this.declineUnknown = declineUnknown;
        method = new DynamicMethod(
            "Read" + typeof(TRecord).Name,
            typeof(bool),
            [typeof(JsonlObjectReaderState<TRecord>), typeof(JsonlLineCursor).MakeByRefType(), typeof(TRecord).MakeByRefType()],
            typeof(JsonlLineCursor).Module,
            skipVisibility: true);
        il = method.GetILGenerator();
        record = il.DeclareLocal(typeof(TRecord));
        seen = il.DeclareLocal(typeof(ulong));
        next = il.DeclareLocal(typeof(int));
        values = [.. members.Select(member => il.DeclareLocal(member.Property.PropertyType))];
        readLabels = [.. members.Select(_ => il.DefineLabel())];
        lookUp = il.DefineLabel();
        end = il.DefineLabel();
        decline = il.DefineLabel();
    }

    /// <summary>Compiles the method.</summary>
    /// <param name="create">Creates an empty record, when there is no constructor to call.</param>
    public JsonlReadObject<TRecord> Compile(Func<TRecord>? create)
    {
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Initobj, typeof(TRecord));
        if (constructor is null)
            EmitCreateEmpty();
        for (int i = 0; i < members.Count; i++)
        {
            EmitExpectedName(i);
            il.MarkLabel(readLabels[i]);
            EmitReadMember(i);
        }
        EmitGoToLookUp(members.Count);
        EmitLookUp();
        EmitEnd();
        il.MarkLabel(decline);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);

        var state = new JsonlObjectReaderState<TRecord>(
            [.. members.Select(member => Encoding.UTF8.GetBytes(member.Property.Name))],
            [.. members.Select(member => member.Reader)],
            create);
        return method.CreateDelegate<JsonlReadObject<TRecord>>(state);
    }

    private bool TracksMembers => constructor is not null || members.Any(member => member.MustAppear);

    private void EmitCreateEmpty()
    {
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, GetStateField(nameof(JsonlObjectReaderState<>.Create)));
        il.Emit(OpCodes.Callvirt, typeof(Func<TRecord>).GetMethod(nameof(Func<>.Invoke))!);
        il.Emit(OpCodes.Stloc, record);
    }

    /// <summary>Goes on to read the member when its name comes next, and to the name lookup otherwise.</summary>
    private void EmitExpectedName(int index)
    {
        // A name with a quote or backslash is escaped on the line too.
        byte[] name = JsonEncodedText.Encode(members[index].Property.Name, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).EncodedUtf8Bytes.ToArray();
        byte[] token = [index == 0 ? (byte)'{' : (byte)',', (byte)'"', .. name, (byte)'"', (byte)':'];
        Label differs = il.DefineLabel();
        foreach (JsonlTokenPart part in JsonlTokenPart.Split(token))
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I8, part.Bytes);
            il.Emit(OpCodes.Ldc_I8, part.Mask);
            il.Emit(OpCodes.Ldc_I4, part.Offset);
            il.Emit(OpCodes.Call, GetCursorMethod(nameof(JsonlLineCursor.IsNext)));
            il.Emit(OpCodes.Brfalse, differs);
        }
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4, token.Length);
        il.Emit(OpCodes.Call, GetCursorMethod(nameof(JsonlLineCursor.SkipToken)));
        il.Emit(OpCodes.Br, readLabels[index]);
        il.MarkLabel(differs);
        EmitGoToLookUp(index);
    }

    private void EmitGoToLookUp(int expected)
    {
        il.Emit(OpCodes.Ldc_I4, expected);
        il.Emit(OpCodes.Stloc, next);
        il.Emit(OpCodes.Br, lookUp);
    }

    private void EmitReadMember(int index)
    {
        JsonlReadMember member = members[index];
        if (!member.ReadMethod.IsStatic)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, GetStateField(nameof(JsonlObjectReaderState<>.Readers)));
            il.Emit(OpCodes.Ldc_I4, index);
            il.Emit(OpCodes.Ldelem_Ref);
        }
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, values[index]);
        il.Emit(member.ReadMethod.IsStatic ? OpCodes.Call : OpCodes.Callvirt, member.ReadMethod);
        il.Emit(OpCodes.Brfalse, decline);

        if (constructor is null)
            EmitSetMember(index);
        if (TracksMembers)
        {
            il.Emit(OpCodes.Ldloc, seen);
            il.Emit(OpCodes.Ldc_I8, 1L << index);
            il.Emit(OpCodes.Or);
            il.Emit(OpCodes.Stloc, seen);
        }
    }

    private void EmitSetMember(int index)
    {
        il.Emit(typeof(TRecord).IsValueType ? OpCodes.Ldloca : OpCodes.Ldloc, record);
        il.Emit(OpCodes.Ldloc, values[index]);
        if (members[index].Property.AttributeProvider is FieldInfo field)
            il.Emit(OpCodes.Stfld, field);
        else
            il.Emit(typeof(TRecord).IsValueType ? OpCodes.Call : OpCodes.Callvirt, ((PropertyInfo)members[index].Property.AttributeProvider!).SetMethod!);
    }

    private void EmitLookUp()
    {
        il.MarkLabel(lookUp);
        LocalBuilder found = il.DeclareLocal(typeof(int));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, next);
        il.Emit(OpCodes.Call, typeof(JsonlObjectReaderState<TRecord>).GetMethod(nameof(JsonlObjectReaderState<>.FindMember), INSTANCE_MEMBERS)!);
        il.Emit(OpCodes.Stloc, found);
        il.Emit(OpCodes.Ldloc, found);
        il.Emit(OpCodes.Switch, readLabels);
        il.Emit(OpCodes.Ldloc, found);
        il.Emit(OpCodes.Ldc_I4, JsonlObjectReader<TRecord>.NO_NAME);
        il.Emit(OpCodes.Beq, end);
        if (declineUnknown)
        {
            il.Emit(OpCodes.Br, decline);
            return;
        }
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, GetCursorMethod(nameof(JsonlLineCursor.TrySkipValue)));
        il.Emit(OpCodes.Brfalse, decline);
        il.Emit(OpCodes.Br, lookUp);
    }

    private void EmitEnd()
    {
        il.MarkLabel(end);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, typeof(JsonlLineCursor).GetProperty(nameof(JsonlLineCursor.IsObjectEnd), INSTANCE_MEMBERS)!.GetMethod!);
        il.Emit(OpCodes.Brfalse, decline);

        long mustAppear = 0;
        for (int i = 0; i < members.Count; i++)
            mustAppear |= members[i].MustAppear ? 1L << i : 0;
        if (mustAppear != 0)
        {
            il.Emit(OpCodes.Ldloc, seen);
            il.Emit(OpCodes.Ldc_I8, mustAppear);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Ldc_I8, mustAppear);
            il.Emit(OpCodes.Bne_Un, decline);
        }

        if (constructor is not null)
            EmitCallConstructor(constructor);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldloc, record);
        il.Emit(OpCodes.Stobj, typeof(TRecord));
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
    }

    private void EmitCallConstructor(ConstructorInfo target)
    {
        int parameterCount = target.GetParameters().Length;
        for (int parameter = 0; parameter < parameterCount; parameter++)
            il.Emit(OpCodes.Ldloc, values[FindParameterMember(parameter)]);
        il.Emit(OpCodes.Newobj, target);
        il.Emit(OpCodes.Stloc, record);

        for (int i = 0; i < members.Count; i++)
        {
            if (members[i].ParameterIndex >= 0)
                continue;
            Label missing = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, seen);
            il.Emit(OpCodes.Ldc_I8, 1L << i);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brfalse, missing);
            EmitSetMember(i);
            il.MarkLabel(missing);
        }
    }

    private int FindParameterMember(int parameter)
    {
        for (int i = 0; i < members.Count; i++)
        {
            if (members[i].ParameterIndex == parameter)
                return i;
        }
        throw new InvalidOperationException("Every constructor parameter must have a member.");
    }

    private static FieldInfo GetStateField(string name) => typeof(JsonlObjectReaderState<TRecord>).GetField(name, INSTANCE_MEMBERS)!;

    private static MethodInfo GetCursorMethod(string name) => typeof(JsonlLineCursor).GetMethod(name, INSTANCE_MEMBERS)!;
}
