using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace RubyCore
{
    public class RbType : RbObject
    {
        #region 类型码常量
        public const int T_NONE     = 0x00;

        public const int T_OBJECT   = 0x01;
        public const int T_CLASS    = 0x02;
        public const int T_MODULE   = 0x03;
        public const int T_FLOAT    = 0x04;
        public const int T_STRING   = 0x05;
        public const int T_REGEXP   = 0x06;
        public const int T_ARRAY    = 0x07;
        public const int T_HASH     = 0x08;
        public const int T_STRUCT   = 0x09;
        public const int T_BIGNUM   = 0x0a;
        public const int T_FILE     = 0x0b;
        public const int T_DATA     = 0x0c;
        public const int T_MATCH    = 0x0d;
        public const int T_COMPLEX  = 0x0e;
        public const int T_RATIONAL = 0x0f;

        public const int T_NIL      = 0x11;
        public const int T_TRUE     = 0x12;
        public const int T_FALSE    = 0x13;
        public const int T_SYMBOL   = 0x14;
        public const int T_FIXNUM   = 0x15;
        public const int T_UNDEF    = 0x16;

        public const int T_IMEMO    = 0x1a;
        public const int T_NODE     = 0x1b;
        public const int T_ICLASS   = 0x1c;
        public const int T_ZOMBIE   = 0x1d;
        public const int T_MOVED    = 0x1e;

        public const int RUBY_T_MASK = 0x1f;
        #endregion

        public RbType(VALUE refVal) : base(refVal)
        {
        }

    }

    public class RbClass : RbObject
    {
        public RbClass(VALUE refVal) : base(refVal)
        {
        }
    }

    public class RbTypeMap
    {
        public static RbObject Qfalse;
        public static RbObject Qnil;
        public static RbObject Qtrue;
        public static RbObject Qundef;

        static RbTypeMap()
        {
            Qfalse = new RbObject(0x00);

            Qnil = new RbObject(GetSpecialConstant("Qnil", 0x04, 0x08, 0x04));
            Qtrue = new RbObject(GetSpecialConstant("Qtrue", 0x02, 0x14, 0x14));
            Qundef = new RbObject(GetSpecialConstant("Qundef", 0x06, 0x34, 0x24));
        }

        /// <summary>
        /// 获取当前 Ruby 版本的特殊常量 VALUE
        /// <para>Ruby 1.8 和 1.9 的 Qtrue、Qnil、Qundef 为 0x02、0x04、0x06，Ruby 2.x 为 0x14、0x08、0x34，Ruby 3.x 为 0x14、0x04、0x24</para>
        /// <para>SketchUp Ruby 2.0 x86 使用 Ruby 1.8 的立即值编码，因此该架构优先使用旧布局</para>
        /// <para>优先读取 DLL 导出的全局值，版本数值只用于未导出该全局值的构建</para>
        /// </summary>
        private static VALUE GetSpecialConstant(string name, int ruby18And19Value, int ruby2Value, int ruby3Value)
        {
            var apiVersion = Runtime._ApiVersion;
            if (IntPtr.Size == 4 && apiVersion.Major == 2 && apiVersion.Minor == 0)
            {
                return new VALUE(ruby18And19Value);
            }

            try
            {
                var value = WindowsLoader.GetValueByName(name, Runtime._ApiDll);
                if (!value.IsNull) return value;
            }
            catch
            {
            }

            if (apiVersion.Major >= 3) return new VALUE(ruby3Value);
            if (apiVersion.Major >= 2) return new VALUE(ruby2Value);
            return new VALUE(ruby18And19Value);
        }

    }

}
