using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace RubyCore
{
    /// <summary>
    /// Ruby C API 回调辅助
    /// <para>统一处理托管委托包装、参数转换、异常转换和 delegate 生命周期保活</para>
    /// </summary>
    internal static class RbCallback
    {
        private static readonly object DelegateKeepAliveLock = new object();
        private static readonly List<Delegate> DelegateKeepAlive = new List<Delegate>();

        /// <summary>
        /// Ruby C API 不定长参数函数签名
        /// </summary>
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate VALUE VarArgDelegate(int argc, IntPtr argv, VALUE self);

        /// <summary>
        /// 创建带返回值的 Ruby 回调包装器
        /// </summary>
        internal static VarArgDelegate Create(Func<RbObject, RbObject[], RbObject> func)
        {
            if (func is null) throw new ArgumentNullException(nameof(func));

            var useExceptionBridge = Runtime.RequiresCallbackExceptionBridge;
            return (argc, argv, self) =>
            {
                try
                {
                    var args = ParseArguments(argc, argv);
                    var result = func(self.Obj, args) ?? RbTypeMap.Qnil;
                    return useExceptionBridge ? CreateBridgeResult(false, result).Ref : result.Ref;
                }
                catch (Exception ex)
                {
                    if (useExceptionBridge) return CreateBridgeResult(true, new RbString(ex.Message ?? "CLR 回调异常")).Ref;
                    return RbException.RaiseClrExceptionToRuby(ex);
                }
            };
        }

        /// <summary>
        /// 创建不带返回值的 Ruby 回调包装器
        /// </summary>
        internal static VarArgDelegate Create(Action<RbObject, RbObject[]> action)
        {
            if (action is null) throw new ArgumentNullException(nameof(action));

            var useExceptionBridge = Runtime.RequiresCallbackExceptionBridge;
            return (argc, argv, self) =>
            {
                try
                {
                    var args = ParseArguments(argc, argv);
                    action(self.Obj, args);
                    return useExceptionBridge ? CreateBridgeResult(false, RbTypeMap.Qnil).Ref : RbTypeMap.Qnil.Ref;
                }
                catch (Exception ex)
                {
                    if (useExceptionBridge) return CreateBridgeResult(true, new RbString(ex.Message ?? "CLR 回调异常")).Ref;
                    return RbException.RaiseClrExceptionToRuby(ex);
                }
            };
        }

        /// <summary>
        /// 创建 Ruby 2.0 回调桥接使用的临时方法名
        /// </summary>
        internal static string CreateBridgeCallbackName()
        {
            return "__rubycore_callback_" + Guid.NewGuid().ToString("N");
        }

        /// <summary>
        /// 在托管回调返回后安装 Ruby 层异常包装方法
        /// <para>Ruby 2.0 的包装方法把 CLR 异常消息转换为 Ruby RuntimeError，使调用方的 rescue 能正常处理</para>
        /// </summary>
        internal static void InstallExceptionBridge(VALUE target, string methodName, string callbackName, bool isGlobalFunction)
        {
            var suffix = Guid.NewGuid().ToString("N");
            var targetVariable = "$rubycore_callback_" + suffix + "_target";
            var methodVariable = "$rubycore_callback_" + suffix + "_method";
            var callbackVariable = "$rubycore_callback_" + suffix + "_callback";
            var rubyMethod = new RbSymbol(methodName);
            var rubyCallback = new RbSymbol(callbackName);

            try
            {
                Runtime.rb_gv_set(targetVariable, target);
                Runtime.rb_gv_set(methodVariable, rubyMethod.Ref);
                Runtime.rb_gv_set(callbackVariable, rubyCallback.Ref);

                var defineMethod = isGlobalFunction
                    ? "target.send(:define_method, method_name, wrapper)\ntarget.send(:private, method_name)"
                    : "target.send(:define_method, method_name, wrapper)\ntarget.send(:private, method_name)\ntarget.define_singleton_method(method_name, wrapper)";
                RbEngine.Exec($@"
                    target = {targetVariable}
                    method_name = {methodVariable}
                    callback_name = {callbackVariable}
                    wrapper = proc do |*args|
                      result = __send__(callback_name, *args)
                      raise RuntimeError, result[1] if result[0]
                      result[1]
                    end
                    {defineMethod}
                ");
            }
            finally
            {
                Runtime.rb_gv_set(targetVariable, RbTypeMap.Qnil.Ref);
                Runtime.rb_gv_set(methodVariable, RbTypeMap.Qnil.Ref);
                Runtime.rb_gv_set(callbackVariable, RbTypeMap.Qnil.Ref);
            }
        }

        /// <summary>
        /// 将回调状态和值组合为 Ruby 数组
        /// </summary>
        private static RbArray CreateBridgeResult(bool hasException, RbObject value)
        {
            return new RbArray(new RbBool(hasException), value);
        }

        /// <summary>
        /// 保持托管 delegate 存活
        /// <para>Ruby 只保存 C 函数指针，托管 delegate 需要跟随 Ruby VM 生命周期保活</para>
        /// </summary>
        internal static void KeepAlive(Delegate del)
        {
            if (del is null) throw new ArgumentNullException(nameof(del));

            lock (DelegateKeepAliveLock)
            {
                DelegateKeepAlive.Add(del);
            }
        }

        private static RbObject[] ParseArguments(int argc, IntPtr argv)
        {
            if (argc <= 0) return new RbObject[0];

            var args = new RbObject[argc];

            unsafe
            {
                var ptr = (VALUE*)argv.ToPointer();
                for (var i = 0; i < argc; i++) args[i] = ptr[i].Obj;
            }

            return args;
        }
    }
}
