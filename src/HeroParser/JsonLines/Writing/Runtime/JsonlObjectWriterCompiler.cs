using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using HeroParser.JsonLines.Writing.Binders;

namespace HeroParser.JsonLines.Writing.Runtime;

/// <summary>
/// Compiles the method that writes the members of a record.
/// </summary>
[RequiresDynamicCode("Compiles a method at run time.")]
internal sealed class JsonlObjectWriterCompiler<TRecord>
{
    private const BindingFlags INSTANCE_MEMBERS = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private readonly IReadOnlyList<JsonlWriteMember> members;
    private readonly DynamicMethod method;
    private readonly ILGenerator il;
    private readonly LocalBuilder hasMembers;
    private readonly Label decline;

    /// <summary>Prepares the method.</summary>
    public JsonlObjectWriterCompiler(IReadOnlyList<JsonlWriteMember> members)
    {
        this.members = members;
        method = new DynamicMethod(
            "Write" + typeof(TRecord).Name,
            typeof(bool),
            [typeof(object[]), typeof(TRecord), typeof(JsonlLineWriter).MakeByRefType()],
            typeof(JsonlLineWriter).Module,
            skipVisibility: true);
        il = method.GetILGenerator();
        hasMembers = il.DeclareLocal(typeof(bool));
        decline = il.DefineLabel();
    }

    /// <summary>Compiles the method.</summary>
    public JsonlWriteObject<TRecord> Compile()
    {
        // Whether a member before this one has certainly, or perhaps, been written decides about the comma.
        bool afterMember = false;
        bool afterOptional = false;
        for (int i = 0; i < members.Count; i++)
        {
            JsonlWriteMember member = members[i];
            LocalBuilder value = il.DeclareLocal(member.MemberType);
            Label skip = il.DefineLabel();
            EmitGet(member);
            il.Emit(OpCodes.Stloc, value);
            if (member.IsDefaultMethod is not null)
            {
                il.Emit(OpCodes.Ldloc, value);
                il.Emit(OpCodes.Call, member.IsDefaultMethod);
                il.Emit(OpCodes.Brtrue, skip);
            }

            if (afterMember || !afterOptional)
                EmitToken([afterMember ? (byte)',' : (byte)'{', .. Quote(member)]);
            else
                EmitTokenAfterOptional(member);
            EmitWrite(member, i, value);

            if (member.IsDefaultMethod is null)
                afterMember = true;
            else
                EmitRemember(ref afterOptional);
            il.MarkLabel(skip);
        }
        EmitEnd(afterMember, afterOptional);

        il.MarkLabel(decline);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        return method.CreateDelegate<JsonlWriteObject<TRecord>>(members.Select(member => member.Writer).ToArray());
    }

    private static byte[] Quote(JsonlWriteMember member) => [(byte)'"', .. member.EncodedName, (byte)'"', (byte)':'];

    private void EmitGet(JsonlWriteMember member)
    {
        if (typeof(TRecord).IsValueType)
            il.Emit(OpCodes.Ldarga_S, (byte)1);
        else
            il.Emit(OpCodes.Ldarg_1);
        if (member.Member is FieldInfo field)
            il.Emit(OpCodes.Ldfld, field);
        else
            il.Emit(typeof(TRecord).IsValueType ? OpCodes.Call : OpCodes.Callvirt, ((PropertyInfo)member.Member).GetMethod!);
    }

    private void EmitWrite(JsonlWriteMember member, int index, LocalBuilder value)
    {
        if (!member.WriteMethod.IsStatic)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, index);
            il.Emit(OpCodes.Ldelem_Ref);
        }
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(member.WriteMethod.IsStatic ? OpCodes.Call : OpCodes.Callvirt, member.WriteMethod);
        il.Emit(OpCodes.Brfalse, decline);
    }

    private void EmitRemember(ref bool afterOptional)
    {
        afterOptional = true;
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, hasMembers);
    }

    private void EmitTokenAfterOptional(JsonlWriteMember member)
    {
        Label first = il.DefineLabel();
        Label done = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, hasMembers);
        il.Emit(OpCodes.Brfalse, first);
        EmitToken([(byte)',', .. Quote(member)]);
        il.Emit(OpCodes.Br, done);
        il.MarkLabel(first);
        EmitToken([(byte)'{', .. Quote(member)]);
        il.MarkLabel(done);
    }

    private void EmitEnd(bool afterMember, bool afterOptional)
    {
        if (!afterMember)
        {
            Label isOpen = il.DefineLabel();
            if (afterOptional)
            {
                il.Emit(OpCodes.Ldloc, hasMembers);
                il.Emit(OpCodes.Brtrue, isOpen);
            }
            EmitToken("{"u8.ToArray());
            il.MarkLabel(isOpen);
        }
        EmitToken("}"u8.ToArray());
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
    }

    private void EmitToken(byte[] token)
    {
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4, Math.Max(token.Length, sizeof(long)));
        il.Emit(OpCodes.Call, GetWriterMethod(nameof(JsonlLineWriter.Reserve)));
        foreach (JsonlTokenPart part in JsonlTokenPart.Split(token))
        {
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldc_I8, part.Bytes);
            il.Emit(OpCodes.Ldc_I4, part.Offset);
            il.Emit(OpCodes.Call, GetWriterMethod(nameof(JsonlLineWriter.WriteReserved)));
        }
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4, token.Length);
        il.Emit(OpCodes.Call, GetWriterMethod(nameof(JsonlLineWriter.CommitReserved)));
    }

    private static MethodInfo GetWriterMethod(string name) => typeof(JsonlLineWriter).GetMethod(name, INSTANCE_MEMBERS)!;
}
