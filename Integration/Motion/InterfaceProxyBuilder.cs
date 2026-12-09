using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace MozaPlugin.Integration.Motion
{
    /// <summary>
    /// Builds, at run time, a class that implements a host interface the plugin cannot name at compile
    /// time because SimHub declares it <c>internal</c> (<c>IMotionCompensation</c>). Every interface method
    /// forwards to an inner instance; the method named <c>hookMethod</c> that takes a <c>hookArg</c> also
    /// calls <c>before(gate, arg)</c> ahead of the inner call and <c>after(gate, arg)</c> in a finally.
    ///
    /// The generated assembly carries <c>IgnoresAccessChecksToAttribute</c> for the interface's assembly
    /// (the mechanism <c>System.Reflection.DispatchProxy</c> uses), which lets a dynamic assembly implement
    /// and call a non-public interface; the attribute type is defined in the same dynamic module, as the
    /// runtime matches it by name. The gate type and its two methods must be public.
    /// Nothing is looked up by name, so nothing here breaks silently when SimHub renames a member.
    /// </summary>
    internal static class InterfaceProxyBuilder
    {
        private const string AssemblyNameText = "AZOM.HostInterfaceProxies";
        private static ModuleBuilder? s_module;
        private static readonly object s_lock = new object();
        private static int s_count;

        /// <summary>
        /// A type with a public constructor <c>(iface inner, gateType gate)</c>. Throws when the runtime
        /// refuses it (TypeLoadException on a runtime without access-check skipping).
        /// </summary>
        public static Type Build(Type iface, Type gateType, MethodInfo before, MethodInfo after,
            Type hookArg, string hookMethod)
        {
            if (!iface.IsInterface) throw new ArgumentException("not an interface", nameof(iface));
            lock (s_lock)
            {
                var module = Module(iface.Assembly);
                var tb = module.DefineType($"AZOM.Proxies.{iface.Name}Proxy{++s_count}",
                    TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class, typeof(object), new[] { iface });
                var inner = tb.DefineField("_inner", iface, FieldAttributes.Private | FieldAttributes.InitOnly);
                var gate = tb.DefineField("_gate", gateType, FieldAttributes.Private | FieldAttributes.InitOnly);

                var ctor = tb.DefineConstructor(MethodAttributes.Public | MethodAttributes.HideBySig,
                    CallingConventions.Standard, new[] { iface, gateType });
                var il = ctor.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Stfld, inner);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Stfld, gate);
                il.Emit(OpCodes.Ret);

                foreach (var m in iface.GetMethods())
                {
                    var ps = m.GetParameters().Select(p => p.ParameterType).ToArray();
                    var mb = tb.DefineMethod(iface.Name + "." + m.Name,
                        MethodAttributes.Private | MethodAttributes.Virtual | MethodAttributes.Final
                        | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
                        m.ReturnType, ps);
                    il = mb.GetILGenerator();
                    int hookIndex = m.Name == hookMethod ? Array.IndexOf(ps, hookArg) : -1;
                    var result = m.ReturnType == typeof(void) ? null : il.DeclareLocal(m.ReturnType);
                    if (hookIndex >= 0)
                    {
                        EmitGateCall(il, gate, before, hookIndex);
                        il.BeginExceptionBlock();
                    }
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, inner);
                    for (int i = 0; i < ps.Length; i++) il.Emit(OpCodes.Ldarg, (short)(i + 1));
                    il.Emit(OpCodes.Callvirt, m);
                    if (result != null) il.Emit(OpCodes.Stloc, result);
                    if (hookIndex >= 0)
                    {
                        il.BeginFinallyBlock();
                        EmitGateCall(il, gate, after, hookIndex);
                        il.EndExceptionBlock();
                    }
                    if (result != null) il.Emit(OpCodes.Ldloc, result);
                    il.Emit(OpCodes.Ret);
                    tb.DefineMethodOverride(mb, m);
                }
                return tb.CreateType()!;
            }
        }

        private static void EmitGateCall(ILGenerator il, FieldInfo gate, MethodInfo method, int argIndex)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, gate);
            il.Emit(OpCodes.Ldarg, (short)(argIndex + 1));
            il.Emit(method.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, method);
        }

        // Under s_lock. One dynamic assembly per AppDomain; each host assembly it implements interfaces
        // of gets an IgnoresAccessChecksTo entry before the first type for it is built.
        private static ModuleBuilder Module(Assembly host)
        {
            if (s_module == null)
            {
                var name = new AssemblyName(AssemblyNameText);
                var assembly = AppDomain.CurrentDomain.DefineDynamicAssembly(name, AssemblyBuilderAccess.Run);
                s_module = assembly.DefineDynamicModule(AssemblyNameText);
                s_ignoresCtor = DefineIgnoresAccessChecksTo(s_module);
                s_assembly = assembly;
            }
            string hostName = host.GetName().Name;
            if (!s_ignored.Contains(hostName))
            {
                s_assembly!.SetCustomAttribute(new CustomAttributeBuilder(s_ignoresCtor!, new object[] { hostName }));
                s_ignored = s_ignored.Concat(new[] { hostName }).ToArray();
            }
            return s_module;
        }

        private static AssemblyBuilder? s_assembly;
        private static ConstructorInfo? s_ignoresCtor;
        private static string[] s_ignored = new string[0];

        // public sealed class IgnoresAccessChecksToAttribute : Attribute
        // { public IgnoresAccessChecksToAttribute(string assemblyName); public string AssemblyName { get; } }
        // The runtime reads the assembly's attributes itself, so no AttributeUsage is needed.
        private static ConstructorInfo DefineIgnoresAccessChecksTo(ModuleBuilder module)
        {
            var tb = module.DefineType("System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute",
                TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class, typeof(Attribute));
            var field = tb.DefineField("_assemblyName", typeof(string), FieldAttributes.Private | FieldAttributes.InitOnly);
            var ctor = tb.DefineConstructor(MethodAttributes.Public | MethodAttributes.HideBySig,
                CallingConventions.Standard, new[] { typeof(string) });
            var il = ctor.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, typeof(Attribute).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null)!);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, field);
            il.Emit(OpCodes.Ret);

            var getter = tb.DefineMethod("get_AssemblyName",
                MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                typeof(string), Type.EmptyTypes);
            il = getter.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            var prop = tb.DefineProperty("AssemblyName", PropertyAttributes.None, typeof(string), Type.EmptyTypes);
            prop.SetGetMethod(getter);
            return tb.CreateType()!.GetConstructor(new[] { typeof(string) })!;
        }
    }
}
