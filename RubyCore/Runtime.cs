using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace RubyCore
{
    public unsafe partial class Runtime
    {
        #region 配置

        /// <summary>
        /// Ruby 1.9 开始提供 ruby_sysinit，Ruby 1.8 没有该 API
        /// </summary>
        private static readonly Version RubySysInitVersion = new Version(1, 9);

        /// <summary>
        /// Ruby 3.4 开始需要通过 ruby_options 加载内置 Ruby 方法
        /// </summary>
        private static readonly Version RubyBuiltinOptionsVersion = new Version(3, 4);

        /// <summary>
        /// Api DLL 路径
        /// </summary>
        internal static string _ApiDll = RbEngine.GetDefaultApiDll();

        /// <summary>
        /// Api 版本
        /// </summary>
        internal static Version _ApiVersion
        {
            get
            {
                var VerInfo = FileVersionInfo.GetVersionInfo(_ApiDll);
                return new Version(VerInfo.ProductMajorPart, VerInfo.ProductMinorPart, VerInfo.ProductBuildPart, VerInfo.ProductPrivatePart);
            }
        }

        /// <summary>
        /// 判断 Ruby 2.0 是否需要在托管回调返回后再由 Ruby 层抛出异常
        /// <para>SketchUp 的 Ruby 2.0 Windows DLL 无法可靠地从托管回调直接进入 Ruby rescue</para>
        /// </summary>
        internal static bool RequiresCallbackExceptionBridge => _ApiVersion.Major == 2 && _ApiVersion.Minor == 0;

        #endregion

        #region 生命周期

        /// <summary>
        /// Ruby 启动时可能保留的 argv 和 UTF-8 参数内存，在 VM 结束后统一释放
        /// </summary>
        private static IntPtr _startupArguments;

        /// <summary>
        /// 判断模块是否存在
        /// </summary>
        internal static bool IsExistModule
        {
            get
            {
                foreach (var module in WindowsLoader.GetAllModules())
                {
                    if (WindowsLoader.GetProcAddress(module, "ruby_init") != IntPtr.Zero) return true;
                }
                return false;
            }
        }

        /// <summary>
        /// 自动初始化
        /// </summary>
        internal static void AutoInit()
        {
            if (!IsInitialized)
            {
                IsInitialized = IsExistModule;
                if (!IsInitialized)
                {
                    Initialize();
                }
            }
        }

        /// <summary>
        /// 是否已初始化
        /// </summary>
        internal static bool IsInitialized = false;

        /// <summary>
        /// 初始化引擎
        /// <para>Ruby 1.9 及以上先调用 ruby_sysinit，所有版本在导出 ruby_init_stack 时都先登记当前线程栈</para>
        /// <para>Ruby 3.4 及以上还需用 ruby_options 完成内置方法初始化</para>
        /// </summary>
        internal static void Initialize()
        {
            if (IsInitialized) return;

            var apiVersion = _ApiVersion;

            if (apiVersion >= RubySysInitVersion)
            {
                if (Delegates.ruby_sysinit is null)
                {
                    throw new MissingMethodException($"Ruby {apiVersion} 未导出 ruby_sysinit");
                }

                var argc = 0;
                var argvPtr = IntPtr.Zero;
                ruby_sysinit(ref argc, ref argvPtr);
            }

            if (Delegates.ruby_init_stack is not null)
            {
                // ruby_init_stack 从 Ruby 1.8 已存在，必须在 ruby_init 前登记当前线程栈
                var stackMarker = new VALUE(IntPtr.Zero);
                ruby_init_stack(ref stackMarker);
            }

            ruby_init();
            //ruby_setup();

            if (apiVersion >= RubyBuiltinOptionsVersion)
            {
                InitializeBuiltinFeatures();
            }
            else
            {
                ruby_init_loadpath();
            }

            IsInitialized = true;

            Console.WriteLine(new string('-', 50));
            Console.WriteLine($"DllPath: {_ApiDll}");
            Console.Write("Version: ");
            ruby_show_version();
            Console.WriteLine(new string('-', 50));
            //RbEngine.ShowConfigInfo();

            //Console.WriteLine($">>>>>>>>>>>>>>>>>> {new VALUE(0x04).Obj} | {new RbObject(0x04)}");

        }

        /// <summary>
        /// 通过空脚本启动选项完成 Ruby 3.4 及以上版本的核心方法和加载路径初始化
        /// <para>禁用 gems 和 RUBYOPT，避免嵌入宿主依赖外部 Ruby 安装配置</para>
        /// </summary>
        private static void InitializeBuiltinFeatures()
        {
            var arguments = new[] { "RubyCore", "--disable-gems", "--disable-rubyopt", "-e", string.Empty };
            var encodedArguments = arguments.Select(Encodings.UTF8.GetBytes).ToArray();
            var pointerBytes = (arguments.Length + 1) * IntPtr.Size;
            var bufferSize = pointerBytes + encodedArguments.Sum(argument => argument.Length + 1);
            _startupArguments = Marshal.AllocHGlobal(bufferSize);

            // 将 argv 指针表和字符串放在同一块内存中，避免 Ruby 保存已经失效的临时指针
            var stringOffset = pointerBytes;
            for (var i = 0; i < encodedArguments.Length; i++)
            {
                var argument = encodedArguments[i];
                var argumentPointer = IntPtr.Add(_startupArguments, stringOffset);
                Marshal.WriteIntPtr(_startupArguments, i * IntPtr.Size, argumentPointer);
                Marshal.Copy(argument, 0, argumentPointer, argument.Length);
                Marshal.WriteByte(argumentPointer, argument.Length, 0);
                stringOffset += argument.Length + 1;
            }
            Marshal.WriteIntPtr(_startupArguments, arguments.Length * IntPtr.Size, IntPtr.Zero);

            var node = ruby_options(arguments.Length, _startupArguments);
            if (ruby_executable_node(node, out var status) == 0)
            {
                throw new InvalidOperationException($"Ruby 核心初始化失败，退出状态 {status}");
            }

            status = ruby_exec_node(node);
            if (status != 0) throw new InvalidOperationException($"Ruby 空脚本初始化失败，退出状态 {status}");
        }

        /// <summary>
        /// 结束引擎
        /// </summary>
        internal static void Shutdown()
        {
            if (!IsInitialized) return;

            ReleasePendingValueRoots();
            ruby_finalize();
            Marshal.FreeHGlobal(_startupArguments);
            _startupArguments = IntPtr.Zero;
            //GC.Collect();
            //GC.WaitForPendingFinalizers();

            IsInitialized = false;
        }

        #endregion

        #region VALUE 生命周期

        private static readonly ConcurrentQueue<IntPtr> PendingValueRootReleases = new ConcurrentQueue<IntPtr>();

        /// <summary>
        /// 注册由 CLR 包装对象持有的 Ruby VALUE
        /// <para>返回值是稳定的 VALUE 存储地址，Ruby GC 压缩对象时会同步更新其中的值</para>
        /// </summary>
        internal static IntPtr RegisterValueRoot(VALUE value)
        {
            if (!IsInitialized) return IntPtr.Zero;

            ReleasePendingValueRoots();

            var address = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(address, value.Pointer);

            try
            {
                rb_gc_register_address(address);
                return address;
            }
            catch
            {
                Marshal.FreeHGlobal(address);
                throw;
            }
        }

        /// <summary>
        /// 延迟释放 Ruby VALUE 根
        /// <para>CLR 终结器线程不能直接调用 Ruby C API，因此只在这里登记待释放地址</para>
        /// </summary>
        internal static void QueueValueRootRelease(IntPtr address)
        {
            if (address == IntPtr.Zero) return;

            if (!IsInitialized)
            {
                Marshal.FreeHGlobal(address);
                return;
            }

            PendingValueRootReleases.Enqueue(address);
        }

        /// <summary>
        /// 在 Ruby 调用线程注销并释放待处理的 VALUE 根
        /// </summary>
        internal static void ReleasePendingValueRoots()
        {
            if (!IsInitialized) return;

            while (PendingValueRootReleases.TryDequeue(out var address))
            {
                rb_gc_unregister_address(address);
                Marshal.FreeHGlobal(address);
            }
        }

        #endregion

        #region 加载路径

        /// <summary>
        /// 添加 Ruby 加载路径
        /// </summary>
        internal static void AddLoadPath(string directory)
        {
            var rubyPath = directory.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
            using (var pathPtr = new StrPtr(rubyPath))
            {
                ruby_incpush(pathPtr.Pointer);
            }

            // 旧实现：直接操作 Ruby 的 $LOAD_PATH
            // var loadPath = rb_gv_get("$LOAD_PATH");
            // var pathValue = rb_utf8_str_new_cstr(rubyPath);
            // var exists = rb_funcallv(loadPath, rb_intern("include?"), pathValue);
            //
            // if (!new RbBool(exists).Value)
            // {
            //     rb_funcallv(loadPath, rb_intern("unshift"), pathValue);
            // }
        }

        /// <summary>
        /// 获取 Ruby 加载路径
        /// </summary>
        internal static VALUE LoadPath => rb_gv_get("$LOAD_PATH");

        #endregion

        #region 类型辅助

        /// <summary>
        /// 获取 Ruby 对象的类名
        /// </summary>
        internal static string GetClassName(VALUE value)
        {
            var klass = rb_obj_class(value);
            var name = rb_class_name(klass);
            var ptr = rb_string_value_cstr(ref name);
            return StrPtr.PtrToString(ptr);
        }

        #endregion

        #region Api

        #region 引擎
        /// <summary>
        /// 初始化 Ruby 运行时参数
        /// </summary>
        internal static void ruby_sysinit(ref int argc, ref IntPtr argv) => Delegates.ruby_sysinit(ref argc, ref argv);

        /// <summary>
        /// 设置 Ruby 运行时
        /// </summary>
        internal static void ruby_setup() => Delegates.ruby_setup();

        /// <summary>
        /// 注册当前线程的 Ruby 栈边界
        /// </summary>
        internal static void ruby_init_stack(ref VALUE stackMarker) => Delegates.ruby_init_stack(ref stackMarker);

        /// <summary>
        /// 解析 Ruby 启动选项并加载内置 Ruby 方法
        /// </summary>
        internal static IntPtr ruby_options(int argc, IntPtr argv) => Delegates.ruby_options(argc, argv);

        /// <summary>
        /// 判断 Ruby 启动选项返回值是否为可执行节点，并取得退出状态
        /// </summary>
        internal static int ruby_executable_node(IntPtr node, out int status) => Delegates.ruby_executable_node(node, out status);

        /// <summary>
        /// 执行 Ruby 节点并返回状态，保留 VM 供后续嵌入调用
        /// </summary>
        internal static int ruby_exec_node(IntPtr node) => Delegates.ruby_exec_node(node);

        /// <summary>
        /// 初始化 Ruby 运行时
        /// </summary>
        internal static void ruby_init() => Delegates.ruby_init();

        /// <summary>
        /// 初始化标准库加载路径
        /// </summary>
        internal static void ruby_init_loadpath() => Delegates.ruby_init_loadpath();

        /// <summary>
        /// 添加 Ruby require 搜索路径
        /// </summary>
        internal static void ruby_incpush(IntPtr path) => Delegates.ruby_incpush(path);

        /// <summary>
        /// 结束 Ruby 运行时
        /// </summary>
        internal static void ruby_finalize() => Delegates.ruby_finalize();

        /// <summary>
        /// 输出 Ruby 版本信息
        /// </summary>
        internal static void ruby_show_version() => Delegates.ruby_show_version();

        /// <summary>
        /// 执行 Ruby 脚本
        /// </summary>
        internal static VALUE rb_eval_string(StrPtr str) => Delegates.rb_eval_string(str);

        /// <summary>
        /// 以保护模式执行 Ruby 脚本
        /// </summary>
        internal static VALUE rb_eval_string_protect(StrPtr str, out int state) => Delegates.rb_eval_string_protect(str, out state);

        /// <summary>
        /// 以保护模式加载 Ruby 脚本文件
        /// </summary>
        internal static void rb_load_protect(VALUE filePath, int wrap, out int state)
        {
            if (Delegates.rb_load is null)
            {
                Delegates.rb_load_protect(filePath, wrap, out state);
            }
            else
            {
                // SketchUp 的 Ruby 2.2 在 rb_load_protect 处理脚本异常时崩溃
                // 复用 rb_protect 的异常边界，保留原生 rb_load 的文件和 wrap 语义
                var arguments = rb_ary_new();
                rb_ary_push(arguments, filePath);
                rb_ary_push(arguments, wrap == 0 ? RbTypeMap.Qfalse.Ref : RbTypeMap.Qtrue.Ref);
                rb_protect(LoadProtectFunc, arguments, out state);
            }
        }

        /// <summary>
        /// 以保护模式调用 Ruby C API
        /// </summary>
        internal static VALUE rb_protect(Delegates.Delegate_rb_protect_func proc, VALUE data, out int state) => Delegates.rb_protect(proc, data, out state);

        /// <summary>
        /// 调用 Ruby C API rb_require
        /// </summary>
        internal static VALUE rb_require(IntPtr feature) => Delegates.rb_require(feature);

        /// <summary>
        /// 以保护模式加载 Ruby feature
        /// </summary>
        internal static VALUE rb_require_protect(VALUE feature, out int state) => rb_protect(RequireProtectFunc, feature, out state);

        /// <summary>
        /// 调用 Ruby 的 p 输出对象
        /// </summary>
        internal static void rb_p(VALUE obj) => Delegates.rb_p(obj);

        /// <summary>
        /// 向 Ruby IO 写入多行输出
        /// </summary>
        internal static void rb_io_puts(int argc, IntPtr[] argv, VALUE io) => Delegates.rb_io_puts(argc, argv, io);
        
        #endregion

        #region 模块
        /// <summary>
        /// 定义模块
        /// </summary>
        /// <param name="name">模块名称</param>
        /// <returns>模块对象</returns>
        internal static VALUE rb_define_module(string name) => Delegates.rb_define_module(name);

        /// <summary>
        /// 定义模块函数
        /// </summary>
        /// <param name="klass">模块</param>
        /// <param name="mid">函数名称</param>
        /// <param name="func">函数委托</param>
        /// <param name="arity">参数数量</param>
        internal static void rb_define_module_function(VALUE klass, string mid, Delegate func, int arity) => Delegates.rb_define_module_function(klass, mid, func, arity);

        /// <summary>
        /// 定义全局函数
        /// </summary>
        /// <param name="name">函数名称</param>
        /// <param name="func">函数委托</param>
        /// <param name="arity">参数数量</param>
        internal static void rb_define_global_function(string name, Delegate func, int arity) => Delegates.rb_define_global_function(name, func, arity);

        /// <summary>
        /// 获取顶层 Object 类
        /// </summary>
        internal static VALUE rb_cObject() => WindowsLoader.GetValueByName("rb_cObject", _ApiDll);

        /// <summary>
        /// 获取 Ruby 常量
        /// </summary>
        internal static VALUE rb_const_get(VALUE klass, ID id) => Delegates.rb_const_get(klass, id);

        /// <summary>
        /// 设置 Ruby 常量
        /// </summary>
        internal static void rb_const_set(VALUE klass, ID id, VALUE value) => Delegates.rb_const_set(klass, id, value);

        /// <summary>
        /// 以保护模式获取 Ruby 常量
        /// </summary>
        internal static VALUE rb_const_get_protect(VALUE klass, VALUE name, out int state)
        {
            var args = rb_ary_new();
            rb_ary_push(args, klass);
            rb_ary_push(args, name);

            return rb_protect(ConstGetProtectFunc, args, out state);
        }

        /// <summary>
        /// 以保护模式设置 Ruby 常量
        /// </summary>
        internal static VALUE rb_const_set_protect(VALUE klass, VALUE name, VALUE value, out int state)
        {
            var args = rb_ary_new();
            rb_ary_push(args, klass);
            rb_ary_push(args, name);
            rb_ary_push(args, value);

            return rb_protect(ConstSetProtectFunc, args, out state);
        }

        #endregion

        #region 对象
        /// <summary>
        /// Ruby 对象转字符串
        /// </summary>
        internal static VALUE rb_obj_as_string(VALUE obj) => Delegates.rb_obj_as_string(obj);

        /// <summary>
        /// 获取对象类别
        /// </summary>
        internal static VALUE rb_obj_class(VALUE obj) => Delegates.rb_obj_class(obj);
        //internal static string rb_obj_classname(VALUE obj) => Delegates.rb_obj_classname(obj);

        /// <summary>
        /// 以保护模式判断对象是否响应指定方法
        /// <para>rb_respond_to 可能调用 respond_to_missing?，因此仍需通过 rb_protect 隔离 Ruby 异常</para>
        /// </summary>
        internal static bool rb_respond_to_protect(VALUE obj, ID id, out int state)
        {
            var data = new RespondToProtectData(obj, id);
            var handle = GCHandle.Alloc(data);

            try
            {
                rb_protect(RespondToProtectFunc, new VALUE(GCHandle.ToIntPtr(handle)), out state);
                return data.Result != 0;
            }
            finally
            {
                handle.Free();
            }
        }

        /// <summary>
        /// 获取 Ruby 对象哈希值
        /// </summary>
        internal static VALUE rb_hash(VALUE obj) => Delegates.rb_hash(obj);

        #endregion

        #region GC

        /// <summary>
        /// 注册 Ruby GC 根地址
        /// </summary>
        internal static void rb_gc_register_address(IntPtr address) => Delegates.rb_gc_register_address(address);

        /// <summary>
        /// 注销 Ruby GC 根地址
        /// </summary>
        internal static void rb_gc_unregister_address(IntPtr address) => Delegates.rb_gc_unregister_address(address);

        #endregion

        #region 字符串
        /// <summary>
        /// Ruby 字符串对象转 C 字符串
        /// </summary>
        internal static IntPtr rb_string_value_cstr(ref VALUE str) => Delegates.rb_string_value_cstr(ref str);

        /// <summary>
        /// 创建 Ruby 字符串
        /// </summary>
        internal static VALUE rb_str_new_cstr(string str)
        {
            using var text = new StrPtr(str);
            return Delegates.rb_str_new_cstr(text);
        }

        /// <summary>
        /// 创建 UTF-8 Ruby 字符串
        /// </summary>
        internal static VALUE rb_utf8_str_new_cstr(string str)
        {
            using var text = new StrPtr(str);
            if (Delegates.rb_utf8_str_new_cstr is not null) return Delegates.rb_utf8_str_new_cstr(text);

            // 2.0 提供编码 API，1.8 的 String 则直接保存 UTF-8 字节
            var value = Delegates.rb_str_new_cstr(text);
            if (Delegates.rb_enc_associate is not null) return Delegates.rb_enc_associate(value, Delegates.rb_utf8_encoding());
            return value;
        }

        #endregion

        #region 数值
        /// <summary>
        /// Ruby 数值转 32 位整数
        /// </summary>
        internal static int rb_num2int(VALUE num) => Delegates.rb_num2int(num);

        /// <summary>
        /// Ruby 数值转 64 位整数
        /// </summary>
        internal static long rb_num2ll(VALUE num) => Delegates.rb_num2ll(num);

        /// <summary>
        /// Ruby 数值转双精度浮点数
        /// </summary>
        internal static double rb_num2dbl(VALUE num) => Delegates.rb_num2dbl(num);

        /// <summary>
        /// 32 位整数转 Ruby 整数
        /// </summary>
        internal static VALUE rb_int2inum(int num) => Delegates.rb_int2inum(num);

        /// <summary>
        /// 64 位整数转 Ruby 整数
        /// </summary>
        internal static VALUE rb_ll2inum(long num) => Delegates.rb_ll2inum(num);

        /// <summary>
        /// 创建 Ruby 浮点数
        /// </summary>
        internal static VALUE rb_float_new(double num) => Delegates.rb_float_new(num);

        #endregion

        #region 全局变量
        /// <summary>
        /// 获取全局变量
        /// </summary>
        internal static VALUE rb_gv_get(string name) => Delegates.rb_gv_get(name);

        /// <summary>
        /// 设置全局变量
        /// </summary>
        internal static VALUE rb_gv_set(string name, VALUE value) => Delegates.rb_gv_set(name, value);

        #endregion

        #region 调用
        /// <summary>
        /// 查找或创建指定名称的符号
        /// </summary>
        internal static ID rb_intern(string name) => Delegates.rb_intern(name);

        /// <summary>
        /// ID 转 Ruby Symbol 对象
        /// </summary>
        internal static VALUE rb_id2sym(ID id)
        {
            if (Delegates.rb_id2sym is not null) return Delegates.rb_id2sym(id);

            // 老版本只在头文件提供 ID2SYM 宏，通过名称创建 Symbol 可避开 VALUE 位布局差异
            var name = new StrPtr { Pointer = Delegates.rb_id2name(id) };
            return InvokeLegacyMethod(Delegates.rb_str_new_cstr(name), "to_sym");
        }

        /// <summary>
        /// Ruby Symbol 对象转 ID
        /// </summary>
        internal static ID rb_sym2id(VALUE symbol) => Delegates.rb_sym2id(symbol);

        /// <summary>
        /// 调用对象方法
        /// </summary>
        internal static VALUE rb_funcall(VALUE recv, ID mid, params VALUE[] argv) => Delegates.rb_funcall(recv, mid, argv.Length, argv);

        /// <summary>
        /// 使用参数数组调用对象方法
        /// </summary>
        internal static VALUE rb_funcallv(VALUE recv, ID mid, params VALUE[] argv)
        {
            if (argv is null || argv.Length == 0)
            {
                return Delegates.rb_funcallv(recv, mid, 0, IntPtr.Zero);
            }

            fixed (VALUE* argvPtr = argv)
            {
                return Delegates.rb_funcallv(recv, mid, argv.Length, (IntPtr)argvPtr);
            }
        }

        /// <summary>
        /// 以保护模式调用对象方法
        /// </summary>
        internal static VALUE rb_funcallv_protect(VALUE recv, ID mid, VALUE[] argv, out int state)
        {
            var data = new FuncallProtectData(recv, mid, argv ?? new VALUE[0]);
            var handle = GCHandle.Alloc(data);

            try
            {
                return rb_protect(FuncallProtectFunc, new VALUE(GCHandle.ToIntPtr(handle)), out state);
            }
            finally
            {
                handle.Free();
            }
        }

        /// <summary>
        /// 在旧 DLL 缺少专用导出时，通过受保护的方法调用完成同一操作
        /// </summary>
        private static VALUE InvokeLegacyMethod(VALUE receiver, string methodName, params VALUE[] arguments)
        {
            var result = rb_funcallv_protect(receiver, rb_intern(methodName), arguments, out var state);
            if (state != 0) RbException.CatchThrowToCLR();
            return result;
        }

        /// <summary>
        /// 当前 Ruby API DLL 是否导出 rb_block_call
        /// </summary>
        internal static bool HasBlockCall => Delegates.rb_block_call != null;

        /// <summary>
        /// 使用 Ruby C API 调用 each，并将 yield 的对象收集为数组
        /// </summary>
        internal static VALUE rb_each_to_array_protect(VALUE obj, out int state)
        {
            var data = new EachProtectData(obj);
            var handle = GCHandle.Alloc(data);

            try
            {
                return rb_protect(EachProtectFunc, new VALUE(GCHandle.ToIntPtr(handle)), out state);
            }
            finally
            {
                handle.Free();
            }
        }

        #endregion

        #region 异常
        /// <summary>
        /// 获取异常信息
        /// </summary>
        internal static VALUE rb_errinfo()
        {
            if (Delegates.rb_errinfo is not null) return Delegates.rb_errinfo();
            return new VALUE(Marshal.ReadIntPtr(Delegates.ruby_errinfo));
        }

        /// <summary>
        /// 设置异常信息
        /// </summary>
        internal static void rb_set_errinfo(VALUE err)
        {
            if (Delegates.rb_set_errinfo is not null)
            {
                Delegates.rb_set_errinfo(err);
            }
            else
            {
                // Ruby 1.8 通过可写的 ruby_errinfo 全局变量保存当前异常
                Marshal.WriteIntPtr(Delegates.ruby_errinfo, err.Pointer);
            }
        }

        /// <summary>
        /// 抛出 Ruby 异常对象
        /// </summary>
        internal static void rb_exc_raise(VALUE err) => Delegates.rb_exc_raise(err);

        /// <summary>
        /// 创建 Ruby RuntimeError 异常对象
        /// </summary>
        internal static VALUE rb_new_runtime_error(string message)
        {
            var exceptionClass = WindowsLoader.GetValueByName("rb_eRuntimeError", _ApiDll);
            var messageValue = rb_utf8_str_new_cstr(message ?? string.Empty);
            return rb_funcallv(exceptionClass, rb_intern("new"), messageValue);
        }

        #endregion

        #region 数组
        /// <summary>
        /// 创建 Ruby 数组
        /// </summary>
        internal static VALUE rb_ary_new() => Delegates.rb_ary_new();

        /// <summary>
        /// 向 Ruby 数组追加元素
        /// </summary>
        internal static VALUE rb_ary_push(VALUE array, VALUE value) => Delegates.rb_ary_push(array, value);

        /// <summary>
        /// 获取 Ruby 数组指定索引的元素
        /// </summary>
        internal static VALUE rb_ary_entry(VALUE array, long index)
        {
            // Windows 的 C long 在 x86 和 x64 上都是 32 位
            if (index < int.MinValue || index > int.MaxValue) return RbTypeMap.Qnil.Ref;
            return Delegates.rb_ary_entry(array, (int)index);
        }

        /// <summary>
        /// 设置 Ruby 数组指定索引的元素
        /// </summary>
        internal static void rb_ary_store(VALUE array, long index, VALUE value)
        {
            if (index < int.MinValue || index > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(index));
            Delegates.rb_ary_store(array, (int)index, value);
        }
        #endregion

        #region 哈希
        /// <summary>
        /// 创建 Ruby 哈希
        /// </summary>
        internal static VALUE rb_hash_new() => Delegates.rb_hash_new();

        /// <summary>
        /// 获取 Ruby 哈希指定键的值
        /// </summary>
        internal static VALUE rb_hash_aref(VALUE hash, VALUE key) => Delegates.rb_hash_aref(hash, key);

        /// <summary>
        /// 设置 Ruby 哈希指定键的值
        /// </summary>
        internal static VALUE rb_hash_aset(VALUE hash, VALUE key, VALUE value) => Delegates.rb_hash_aset(hash, key, value);

        /// <summary>
        /// 判断 Ruby 哈希是否包含指定键
        /// </summary>
        internal static VALUE rb_hash_has_key(VALUE hash, VALUE key) => Delegates.rb_hash_has_key?.Invoke(hash, key) ?? InvokeLegacyMethod(hash, "key?", key);

        /// <summary>
        /// 获取 Ruby 哈希键数组
        /// </summary>
        internal static VALUE rb_hash_keys(VALUE hash) => Delegates.rb_hash_keys?.Invoke(hash) ?? InvokeLegacyMethod(hash, "keys");

        /// <summary>
        /// 获取 Ruby 哈希值数组
        /// </summary>
        internal static VALUE rb_hash_values(VALUE hash) => Delegates.rb_hash_values?.Invoke(hash) ?? InvokeLegacyMethod(hash, "values");

        #endregion

        #region 类
        /// <summary>
        /// 获取类名
        /// </summary>
        internal static VALUE rb_class_name(VALUE obj) => Delegates.rb_class_name(obj);

        #endregion


        #endregion

        #region 保护回调

        /// <summary>
        /// 在 rb_protect 中调用旧版 rb_load，参数数组保存路径和 wrap 标志
        /// </summary>
        private static readonly Delegates.Delegate_rb_protect_func LoadProtectFunc = data =>
        {
            var path = rb_ary_entry(data, 0);
            var wrap = rb_ary_entry(data, 1) == RbTypeMap.Qtrue.Ref;
            Delegates.rb_load(path, wrap ? 1 : 0);
            return RbTypeMap.Qnil.Ref;
        };

        /// <summary>
        /// 在 rb_protect 中执行 rb_require
        /// <para>data 是待加载功能名称对应的 Ruby 字符串</para>
        /// </summary>
        private static readonly Delegates.Delegate_rb_protect_func RequireProtectFunc = data => {
            var feature = data;
            var featurePtr = rb_string_value_cstr(ref feature);
            return rb_require(featurePtr);
        };

        /// <summary>
        /// 在 rb_protect 中读取 Ruby 常量
        /// <para>data 数组依次保存模块或类、常量名 Symbol</para>
        /// </summary>
        private static readonly Delegates.Delegate_rb_protect_func ConstGetProtectFunc = data => {
            var klass = rb_ary_entry(data, 0);
            var name = rb_ary_entry(data, 1);
            return rb_const_get(klass, rb_sym2id(name));
        };

        /// <summary>
        /// 在 rb_protect 中设置 Ruby 常量
        /// <para>data 数组依次保存模块或类、常量名 Symbol、常量值</para>
        /// </summary>
        private static readonly Delegates.Delegate_rb_protect_func ConstSetProtectFunc = data => {
            var klass = rb_ary_entry(data, 0);
            var name = rb_ary_entry(data, 1);
            var value = rb_ary_entry(data, 2);
            rb_const_set(klass, rb_sym2id(name), value);
            return value;
        };

        /// <summary>
        /// 在 rb_protect 中执行带参数的 Ruby 方法
        /// <para>data 保存指向 FuncallProtectData 的 GCHandle</para>
        /// </summary>
        private static readonly Delegates.Delegate_rb_protect_func FuncallProtectFunc = data => {
            var handle = GCHandle.FromIntPtr(data.Pointer);
            var callData = (FuncallProtectData)handle.Target;
            return rb_funcallv(callData.Recv, callData.Mid, callData.Args);
        };

        /// <summary>
        /// 在 rb_protect 中判断 Ruby 对象是否响应指定方法
        /// <para>data 保存指向 RespondToProtectData 的 GCHandle，判断结果写回参数载体</para>
        /// </summary>
        private static readonly Delegates.Delegate_rb_protect_func RespondToProtectFunc = data => {
            var handle = GCHandle.FromIntPtr(data.Pointer);
            var respondToData = (RespondToProtectData)handle.Target;
            respondToData.Result = Delegates.rb_respond_to(respondToData.Recv, respondToData.Mid);
            return respondToData.Recv;
        };

        /// <summary>
        /// 在 rb_protect 中调用 each 并收集迭代结果
        /// <para>data 保存指向 EachProtectData 的 GCHandle</para>
        /// </summary>
        private static readonly Delegates.Delegate_rb_protect_func EachProtectFunc = data => {
            var handle = GCHandle.FromIntPtr(data.Pointer);
            var eachData = (EachProtectData)handle.Target;
            eachData.Array = rb_ary_new();
            Delegates.rb_block_call(eachData.Recv, rb_intern("each"), 0, IntPtr.Zero, EachBlockFunc, eachData.Array);
            return eachData.Array;
        };

        /// <summary>
        /// 接收 each 产生的值并追加到结果数组
        /// <para>callbackArg 是 EachProtectFunc 创建的 Ruby 数组</para>
        /// </summary>
        private static readonly Delegates.Delegate_rb_block_call_func EachBlockFunc = (yieldedArg, callbackArg, argc, argv, blockArg) => {
            rb_ary_push(callbackArg, yieldedArg);
            return RbTypeMap.Qnil.Ref;
        };

        /// <summary>
        /// 保存 rb_funcallv 保护调用所需的接收者、方法和参数
        /// </summary>
        private sealed class FuncallProtectData
        {
            /// <summary>
            /// Ruby 方法接收者
            /// </summary>
            internal readonly VALUE Recv;

            /// <summary>
            /// Ruby 方法 ID
            /// </summary>
            internal readonly ID Mid;

            /// <summary>
            /// Ruby 方法参数
            /// </summary>
            internal readonly VALUE[] Args;

            /// <summary>
            /// 创建 Ruby 方法保护调用参数
            /// </summary>
            internal FuncallProtectData(VALUE recv, ID mid, VALUE[] args)
            {
                Recv = recv;
                Mid = mid;
                Args = args;
            }
        }

        /// <summary>
        /// 保存 rb_respond_to 保护调用的输入和结果
        /// </summary>
        private sealed class RespondToProtectData
        {
            /// <summary>
            /// 待检查的 Ruby 对象
            /// </summary>
            internal readonly VALUE Recv;

            /// <summary>
            /// 待检查的 Ruby 方法 ID
            /// </summary>
            internal readonly ID Mid;

            /// <summary>
            /// rb_respond_to 返回的原生布尔值
            /// </summary>
            internal int Result;

            /// <summary>
            /// 创建 Ruby 方法响应检查参数
            /// </summary>
            internal RespondToProtectData(VALUE recv, ID mid)
            {
                Recv = recv;
                Mid = mid;
            }
        }

        /// <summary>
        /// 保存 each 保护调用的迭代对象和结果数组
        /// </summary>
        private sealed class EachProtectData
        {
            /// <summary>
            /// 待迭代的 Ruby 对象
            /// </summary>
            internal readonly VALUE Recv;

            /// <summary>
            /// 收集迭代值的 Ruby 数组
            /// </summary>
            internal VALUE Array;

            /// <summary>
            /// 创建 Ruby 迭代保护调用参数
            /// </summary>
            internal EachProtectData(VALUE recv)
            {
                Recv = recv;
            }
        }

        #endregion

        #region 初始化委托
        internal static class Delegates
        {
            static Delegates()
            {
                if (!File.Exists(_ApiDll))
                {
                    throw new FileNotFoundException($"Api Dll 不存在: {_ApiDll}");
                }

                #region 引擎
                ruby_sysinit = WindowsLoader.TryGetFuncByName<Delegate_ruby_sysinit>(nameof(ruby_sysinit), _ApiDll);
                ruby_setup = WindowsLoader.TryGetFuncByName<Delegate_ruby_setup>(nameof(ruby_setup), _ApiDll);
                ruby_init_stack = WindowsLoader.TryGetFuncByName<Delegate_ruby_init_stack>(nameof(ruby_init_stack), _ApiDll);
                ruby_init = WindowsLoader.GetFuncByName<Delegate_ruby_init>(nameof(ruby_init), _ApiDll);

                // Ruby 3.4 的内置 String 和数值方法需要 ruby_options 完成启动初始化
                if (_ApiVersion >= RubyBuiltinOptionsVersion)
                {
                    ruby_options = WindowsLoader.GetFuncByName<Delegate_ruby_options>(nameof(ruby_options), _ApiDll);
                    ruby_executable_node = WindowsLoader.GetFuncByName<Delegate_ruby_executable_node>(nameof(ruby_executable_node), _ApiDll);
                    ruby_exec_node = WindowsLoader.GetFuncByName<Delegate_ruby_exec_node>(nameof(ruby_exec_node), _ApiDll);
                }

                ruby_init_loadpath = WindowsLoader.GetFuncByName<Delegate_ruby_init_loadpath>(nameof(ruby_init_loadpath), _ApiDll);
                ruby_incpush = WindowsLoader.GetFuncByName<Delegate_ruby_incpush>(nameof(ruby_incpush), _ApiDll);
                ruby_finalize = WindowsLoader.GetFuncByName<Delegate_ruby_finalize>(nameof(ruby_finalize), _ApiDll);
                ruby_show_version = WindowsLoader.GetFuncByName<Delegate_ruby_show_version>(nameof(ruby_show_version), _ApiDll);
                rb_eval_string = WindowsLoader.GetFuncByName<Delegate_rb_eval_string>(nameof(rb_eval_string), _ApiDll);
                rb_eval_string_protect = WindowsLoader.GetFuncByName<Delegate_rb_eval_string_protect>(nameof(rb_eval_string_protect), _ApiDll);
                rb_load_protect = WindowsLoader.GetFuncByName<Delegate_rb_load_protect>(nameof(rb_load_protect), _ApiDll);
                if (_ApiVersion.Major == 2 && _ApiVersion.Minor == 2)
                {
                    rb_load = WindowsLoader.GetFuncByName<Delegate_rb_load>(nameof(rb_load), _ApiDll);
                }
                rb_protect = WindowsLoader.GetFuncByName<Delegate_rb_protect>(nameof(rb_protect), _ApiDll);
                rb_require = WindowsLoader.GetFuncByName<Delegate_rb_require>(nameof(rb_require), _ApiDll);
                rb_p = WindowsLoader.GetFuncByName<Delegate_rb_p>(nameof(rb_p), _ApiDll);
                rb_io_puts = WindowsLoader.GetFuncByName<Delegate_rb_io_puts>(nameof(rb_io_puts), _ApiDll);
                #endregion

                #region 模块
                rb_define_module = WindowsLoader.GetFuncByName<Delegate_rb_define_module>(nameof(rb_define_module), _ApiDll);
                rb_define_module_function = WindowsLoader.GetFuncByName<Delegate_rb_define_module_function>(nameof(rb_define_module_function), _ApiDll);
                rb_define_global_function = WindowsLoader.GetFuncByName<Delegate_rb_define_global_function>(nameof(rb_define_global_function), _ApiDll);
                rb_const_get = WindowsLoader.GetFuncByName<Delegate_rb_const_get>(nameof(rb_const_get), _ApiDll);
                rb_const_set = WindowsLoader.GetFuncByName<Delegate_rb_const_set>(nameof(rb_const_set), _ApiDll);
                #endregion

                #region 对象
                rb_obj_as_string = WindowsLoader.GetFuncByName<Delegate_rb_obj_as_string>(nameof(rb_obj_as_string), _ApiDll);
                rb_obj_class = WindowsLoader.GetFuncByName<Delegate_rb_obj_class>(nameof(rb_obj_class), _ApiDll);
                rb_obj_classname = WindowsLoader.GetFuncByName<Delegate_rb_obj_classname>(nameof(rb_obj_classname), _ApiDll);
                rb_respond_to = WindowsLoader.GetFuncByName<Delegate_rb_respond_to>(nameof(rb_respond_to), _ApiDll);
                rb_hash = WindowsLoader.GetFuncByName<Delegate_rb_hash>(nameof(rb_hash), _ApiDll);
                #endregion

                #region GC
                rb_gc_register_address = WindowsLoader.GetFuncByName<Delegate_rb_gc_register_address>(nameof(rb_gc_register_address), _ApiDll);
                rb_gc_unregister_address = WindowsLoader.GetFuncByName<Delegate_rb_gc_unregister_address>(nameof(rb_gc_unregister_address), _ApiDll);
                #endregion

                #region 字符串
                rb_string_value_cstr = WindowsLoader.GetFuncByName<Delegate_rb_string_value_cstr>(nameof(rb_string_value_cstr), _ApiDll);
                rb_str_new_cstr = WindowsLoader.TryGetFuncByName<Delegate_rb_str_new_cstr>(nameof(rb_str_new_cstr), _ApiDll)
                    ?? WindowsLoader.GetFuncByName<Delegate_rb_str_new_cstr>("rb_str_new2", _ApiDll);
                rb_utf8_str_new_cstr = WindowsLoader.TryGetFuncByName<Delegate_rb_utf8_str_new_cstr>(nameof(rb_utf8_str_new_cstr), _ApiDll);
                if (rb_utf8_str_new_cstr is null)
                {
                    rb_enc_associate = WindowsLoader.TryGetFuncByName<Delegate_rb_enc_associate>(nameof(rb_enc_associate), _ApiDll);
                    if (rb_enc_associate is not null) rb_utf8_encoding = WindowsLoader.GetFuncByName<Delegate_rb_utf8_encoding>(nameof(rb_utf8_encoding), _ApiDll);
                }
                #endregion

                #region 数值
                rb_num2int = WindowsLoader.GetFuncByName<Delegate_rb_num2int>(nameof(rb_num2int), _ApiDll);
                rb_num2ll = WindowsLoader.GetFuncByName<Delegate_rb_num2ll>(nameof(rb_num2ll), _ApiDll);
                rb_num2dbl = WindowsLoader.GetFuncByName<Delegate_rb_num2dbl>(nameof(rb_num2dbl), _ApiDll);
                rb_int2inum = WindowsLoader.GetFuncByName<Delegate_rb_int2inum>(nameof(rb_int2inum), _ApiDll);
                rb_ll2inum = WindowsLoader.GetFuncByName<Delegate_rb_ll2inum>(nameof(rb_ll2inum), _ApiDll);
                rb_float_new = WindowsLoader.TryGetFuncByName<Delegate_rb_float_new>(nameof(rb_float_new), _ApiDll)
                    ?? WindowsLoader.GetFuncByName<Delegate_rb_float_new>("rb_float_new_in_heap", _ApiDll);
                #endregion

                #region 全局变量
                rb_gv_get = WindowsLoader.GetFuncByName<Delegate_rb_gv_get>(nameof(rb_gv_get), _ApiDll);
                rb_gv_set = WindowsLoader.GetFuncByName<Delegate_rb_gv_set>(nameof(rb_gv_set), _ApiDll);
                #endregion

                #region 调用
                rb_intern = WindowsLoader.GetFuncByName<Delegate_rb_intern>(nameof(rb_intern), _ApiDll);
                rb_id2sym = WindowsLoader.TryGetFuncByName<Delegate_rb_id2sym>(nameof(rb_id2sym), _ApiDll);
                if (rb_id2sym is null) rb_id2name = WindowsLoader.GetFuncByName<Delegate_rb_id2name>(nameof(rb_id2name), _ApiDll);
                rb_sym2id = WindowsLoader.TryGetFuncByName<Delegate_rb_sym2id>(nameof(rb_sym2id), _ApiDll)
                    ?? WindowsLoader.GetFuncByName<Delegate_rb_sym2id>("rb_to_id", _ApiDll);
                rb_funcall = WindowsLoader.GetFuncByName<Delegate_rb_funcall>(nameof(rb_funcall), _ApiDll);
                rb_funcallv = WindowsLoader.TryGetFuncByName<Delegate_rb_funcallv>(nameof(rb_funcallv), _ApiDll)
                    ?? WindowsLoader.GetFuncByName<Delegate_rb_funcallv>("rb_funcall2", _ApiDll);
                // Ruby 1.8 通过已有的集合转换或枚举方法迭代
                rb_block_call = WindowsLoader.TryGetFuncByName<Delegate_rb_block_call>(nameof(rb_block_call), _ApiDll);
                #endregion

                #region 异常
                rb_errinfo = WindowsLoader.TryGetFuncByName<Delegate_rb_errinfo>(nameof(rb_errinfo), _ApiDll);
                rb_set_errinfo = WindowsLoader.TryGetFuncByName<Delegate_rb_set_errinfo>(nameof(rb_set_errinfo), _ApiDll);
                if (rb_errinfo is null || rb_set_errinfo is null)
                {
                    ruby_errinfo = WindowsLoader.GetFunction(WindowsLoader.Load(_ApiDll), nameof(ruby_errinfo));
                }
                rb_exc_raise = WindowsLoader.GetFuncByName<Delegate_rb_exc_raise>(nameof(rb_exc_raise), _ApiDll);
                #endregion

                #region 数组
                rb_ary_new = WindowsLoader.GetFuncByName<Delegate_rb_ary_new>(nameof(rb_ary_new), _ApiDll);
                rb_ary_push = WindowsLoader.GetFuncByName<Delegate_rb_ary_push>(nameof(rb_ary_push), _ApiDll);
                rb_ary_entry = WindowsLoader.GetFuncByName<Delegate_rb_ary_entry>(nameof(rb_ary_entry), _ApiDll);
                rb_ary_store = WindowsLoader.GetFuncByName<Delegate_rb_ary_store>(nameof(rb_ary_store), _ApiDll);
                #endregion

                #region 哈希
                rb_hash_new = WindowsLoader.GetFuncByName<Delegate_rb_hash_new>(nameof(rb_hash_new), _ApiDll);
                rb_hash_aref = WindowsLoader.GetFuncByName<Delegate_rb_hash_aref>(nameof(rb_hash_aref), _ApiDll);
                rb_hash_aset = WindowsLoader.GetFuncByName<Delegate_rb_hash_aset>(nameof(rb_hash_aset), _ApiDll);
                rb_hash_has_key = WindowsLoader.TryGetFuncByName<Delegate_rb_hash_has_key>(nameof(rb_hash_has_key), _ApiDll);
                rb_hash_keys = WindowsLoader.TryGetFuncByName<Delegate_rb_hash_keys>(nameof(rb_hash_keys), _ApiDll);
                rb_hash_values = WindowsLoader.TryGetFuncByName<Delegate_rb_hash_values>(nameof(rb_hash_values), _ApiDll);
                #endregion

                #region 类
                rb_class_name = WindowsLoader.GetFuncByName<Delegate_rb_class_name>(nameof(rb_class_name), _ApiDll);
                #endregion
            }

            #region 引擎
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_ruby_sysinit(ref int argc, ref IntPtr argv);
            internal static Delegate_ruby_sysinit ruby_sysinit;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_ruby_setup();
            internal static Delegate_ruby_setup ruby_setup;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_ruby_init_stack(ref VALUE stackMarker);
            internal static Delegate_ruby_init_stack ruby_init_stack;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_ruby_init();
            internal static Delegate_ruby_init ruby_init;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate IntPtr Delegate_ruby_options(int argc, IntPtr argv);
            internal static Delegate_ruby_options ruby_options;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate int Delegate_ruby_executable_node(IntPtr node, out int status);
            internal static Delegate_ruby_executable_node ruby_executable_node;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate int Delegate_ruby_exec_node(IntPtr node);
            internal static Delegate_ruby_exec_node ruby_exec_node;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_ruby_init_loadpath();
            internal static Delegate_ruby_init_loadpath ruby_init_loadpath;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_ruby_incpush(IntPtr path);
            internal static Delegate_ruby_incpush ruby_incpush;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_ruby_finalize();
            internal static Delegate_ruby_finalize ruby_finalize;

            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_ruby_show_version();
            internal static Delegate_ruby_show_version ruby_show_version;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_eval_string(StrPtr str);
            internal static Delegate_rb_eval_string rb_eval_string;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_eval_string_protect(StrPtr str, out int state);
            internal static Delegate_rb_eval_string_protect rb_eval_string_protect;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_rb_load_protect(VALUE filePath, int wrap, out int state);
            internal static Delegate_rb_load_protect rb_load_protect;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_rb_load(VALUE filePath, int wrap);
            internal static Delegate_rb_load rb_load;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_protect_func(VALUE data);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_protect(Delegate_rb_protect_func proc, VALUE data, out int state);
            internal static Delegate_rb_protect rb_protect;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_require(IntPtr feature);
            internal static Delegate_rb_require rb_require;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_p(VALUE obj);
            internal static Delegate_rb_p rb_p;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_io_puts(int argc, IntPtr[] argv, VALUE io);
            internal static Delegate_rb_io_puts rb_io_puts;
            #endregion

            #region 模块
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_define_module(string name);
            internal static Delegate_rb_define_module rb_define_module;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_rb_define_module_function(VALUE klass, string mid, Delegate func, int arity);
            internal static Delegate_rb_define_module_function rb_define_module_function;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_rb_define_global_function(string name, Delegate func, int arity);
            internal static Delegate_rb_define_global_function rb_define_global_function;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_const_get(VALUE klass, ID id);
            internal static Delegate_rb_const_get rb_const_get;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_rb_const_set(VALUE klass, ID id, VALUE value);
            internal static Delegate_rb_const_set rb_const_set;
            #endregion

            #region 对象
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_obj_as_string(VALUE obj);
            internal static Delegate_rb_obj_as_string rb_obj_as_string;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_obj_class(VALUE obj);
            internal static Delegate_rb_obj_class rb_obj_class;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate string Delegate_rb_obj_classname(VALUE obj);
            internal static Delegate_rb_obj_classname rb_obj_classname;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate int Delegate_rb_respond_to(VALUE obj, ID id);
            internal static Delegate_rb_respond_to rb_respond_to;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_hash(VALUE obj);
            internal static Delegate_rb_hash rb_hash;
            #endregion

            #region GC
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_rb_gc_register_address(IntPtr address);
            internal static Delegate_rb_gc_register_address rb_gc_register_address;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_rb_gc_unregister_address(IntPtr address);
            internal static Delegate_rb_gc_unregister_address rb_gc_unregister_address;
            #endregion

            #region 字符串
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate IntPtr Delegate_rb_string_value_cstr(ref VALUE str);
            internal static Delegate_rb_string_value_cstr rb_string_value_cstr;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_str_new_cstr(StrPtr str);
            internal static Delegate_rb_str_new_cstr rb_str_new_cstr;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_utf8_str_new_cstr(StrPtr str);
            internal static Delegate_rb_utf8_str_new_cstr rb_utf8_str_new_cstr;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_enc_associate(VALUE value, IntPtr encoding);
            internal static Delegate_rb_enc_associate rb_enc_associate;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate IntPtr Delegate_rb_utf8_encoding();
            internal static Delegate_rb_utf8_encoding rb_utf8_encoding;
            #endregion

            #region 数值
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate int Delegate_rb_num2int(VALUE num);
            internal static Delegate_rb_num2int rb_num2int;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate long Delegate_rb_num2ll(VALUE num);
            internal static Delegate_rb_num2ll rb_num2ll;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate double Delegate_rb_num2dbl(VALUE num);
            internal static Delegate_rb_num2dbl rb_num2dbl;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_int2inum(int num);
            internal static Delegate_rb_int2inum rb_int2inum;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_ll2inum(long num);
            internal static Delegate_rb_ll2inum rb_ll2inum;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_float_new(double num);
            internal static Delegate_rb_float_new rb_float_new;
            #endregion

            #region 全局变量
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_gv_get(string name);
            internal static Delegate_rb_gv_get rb_gv_get;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_gv_set(string name, VALUE value);
            internal static Delegate_rb_gv_set rb_gv_set;
            #endregion

            #region 调用
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate ID Delegate_rb_intern(string name);
            internal static Delegate_rb_intern rb_intern;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_id2sym(ID id);
            internal static Delegate_rb_id2sym rb_id2sym;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate IntPtr Delegate_rb_id2name(ID id);
            internal static Delegate_rb_id2name rb_id2name;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate ID Delegate_rb_sym2id(VALUE symbol);
            internal static Delegate_rb_sym2id rb_sym2id;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_funcall(VALUE recv, ID mid, int argc, params VALUE[] argv);
            internal static Delegate_rb_funcall rb_funcall;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_funcallv(VALUE recv, ID mid, int argc, IntPtr argv);
            internal static Delegate_rb_funcallv rb_funcallv;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_block_call_func(VALUE yieldedArg, VALUE callbackArg, int argc, IntPtr argv, VALUE blockArg);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_block_call(VALUE obj, ID mid, int argc, IntPtr argv, Delegate_rb_block_call_func blockFunc, VALUE data);
            internal static Delegate_rb_block_call rb_block_call;
            #endregion

            #region 异常
            internal static IntPtr ruby_errinfo;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_errinfo();
            internal static Delegate_rb_errinfo rb_errinfo;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_rb_set_errinfo(VALUE err);
            internal static Delegate_rb_set_errinfo rb_set_errinfo;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_rb_exc_raise(VALUE err);
            internal static Delegate_rb_exc_raise rb_exc_raise;
            #endregion

            #region 数组
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_ary_new();
            internal static Delegate_rb_ary_new rb_ary_new;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_ary_push(VALUE array, VALUE value);
            internal static Delegate_rb_ary_push rb_ary_push;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_ary_entry(VALUE array, int index);
            internal static Delegate_rb_ary_entry rb_ary_entry;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate void Delegate_rb_ary_store(VALUE array, int index, VALUE value);
            internal static Delegate_rb_ary_store rb_ary_store;
            #endregion

            #region 哈希
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_hash_new();
            internal static Delegate_rb_hash_new rb_hash_new;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_hash_aref(VALUE hash, VALUE key);
            internal static Delegate_rb_hash_aref rb_hash_aref;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_hash_aset(VALUE hash, VALUE key, VALUE value);
            internal static Delegate_rb_hash_aset rb_hash_aset;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_hash_has_key(VALUE hash, VALUE key);
            internal static Delegate_rb_hash_has_key rb_hash_has_key;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_hash_keys(VALUE hash);
            internal static Delegate_rb_hash_keys rb_hash_keys;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_hash_values(VALUE hash);
            internal static Delegate_rb_hash_values rb_hash_values;
            #endregion

            #region 类
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            internal delegate VALUE Delegate_rb_class_name(VALUE obj);
            internal static Delegate_rb_class_name rb_class_name;
            #endregion

        }

        #endregion

    }


    /// <summary>
    /// 编码
    /// </summary>
    internal static class Encodings
    {
        public static System.Text.Encoding UTF8 = new UTF8Encoding(false, true);
        public static System.Text.Encoding UTF16 = new UnicodeEncoding(!BitConverter.IsLittleEndian, false, true);
        public static System.Text.Encoding UTF32 = new UTF32Encoding(!BitConverter.IsLittleEndian, false, true);
    }


    /// <summary>
    /// 字符串指针
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct StrPtr : IDisposable
    {
        public IntPtr Pointer { get; set; }
        unsafe byte* Bytes => (byte*)Pointer;

        public StrPtr(string value) : this(value, Encodings.UTF8) { }

        public unsafe StrPtr(string value, Encoding encoding)
        {
            // 将字符串使用指定编码转换为字节数组（不包含 '\0' 终止符）
            var Bytes = encoding.GetBytes(value);

            // 为字符串数据在非托管内存中分配空间，比实际字节数多分配 1 个字节，用于存放结尾的 '\0'（C 风格字符串终止符）
            Pointer = Marshal.AllocHGlobal(checked(Bytes.Length + 1));

            try
            {
                // 将托管字节数组内容复制到非托管内存（Pointer 指向的位置）
                Marshal.Copy(Bytes, 0, Pointer, Bytes.Length);

                // 在非托管内存的最后一个字节写入 0（即 '\0'），确保生成的字符串以 null 结尾，兼容 C/C++、Python 等原生接口
                this.Bytes[Bytes.Length] = 0;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public unsafe string? ToString(Encoding encoding)
        {
            if (encoding is null) throw new ArgumentNullException(nameof(encoding));
            if (this.Pointer == IntPtr.Zero) return null;

            //return encoding.GetString((byte*)this.Pointer, byteCount: checked((int)this.ByteCount));
            return StrPtr.PtrToString(this.Pointer, encoding.IsSingleByte);
        }

        public unsafe nuint ByteCount
        {
            get
            {
                if (this.Pointer == IntPtr.Zero) throw new NullReferenceException();

                nuint zeroIndex = 0;
                while (this.Bytes[zeroIndex] != 0)
                {
                    zeroIndex++;
                }
                return zeroIndex;
            }
        }

        public void Dispose()
        {
            if (Pointer == IntPtr.Zero) return;
            Marshal.FreeHGlobal(Pointer);
            Pointer = IntPtr.Zero;
        }

        /// <summary>
        /// 指针转字符串
        /// </summary>
        /// <param name="Ptr"></param>
        /// <returns></returns>
        public static string PtrToString(IntPtr Ptr, bool IsWChar = false)
        {
            int Length = 0;
            if (!IsWChar)
            {
                while (Marshal.ReadByte(Ptr, Length) != 0) Length++; // 按 1 个字节长度读取
            }
            else
            {
                //return Marshal.PtrToStringUni(Ptr);
                while (Marshal.ReadInt16(Ptr, Length) != 0) Length += 2; // 按 2 个字节长度读取
            }
            byte[] Bytes = new byte[Length];
            Marshal.Copy(Ptr, Bytes, 0, Bytes.Length);

            var encoding = !IsWChar ? Encodings.UTF8 : Encodings.UTF16;

            return encoding.GetString(Bytes);
        }

    }

}
