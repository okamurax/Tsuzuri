using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

// .NET 8 には JavaScriptSerializer（System.Web.Extensions）が無いので、MailStore が使う分だけを System.Text.Json で代える（試験だけ）。
// 書き方は本物と同じではないが、MailStore が書いたものを MailStore が読み直すことだけを確かめる
namespace System.Web.Script.Serialization
{
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    public sealed class ScriptIgnoreAttribute : Attribute
    {
    }

    public sealed class JavaScriptSerializer
    {
        public int MaxJsonLength { get; set; }

        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver
            {
                Modifiers =
                {
                    info =>
                    {
                        foreach (var property in info.Properties.ToList())
                            if (property.AttributeProvider != null && property.AttributeProvider.IsDefined(typeof(ScriptIgnoreAttribute), true))
                                info.Properties.Remove(property);
                    },
                },
            },
        };

        public string Serialize(object value)
        {
            return JsonSerializer.Serialize(value, value.GetType(), Options);
        }

        public T Deserialize<T>(string text)
        {
            return JsonSerializer.Deserialize<T>(text, Options);
        }
    }
}
