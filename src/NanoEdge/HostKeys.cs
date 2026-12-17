using System;
using System.Collections.Generic;
using System.Text;
using System.Windows.Input;

namespace NanoEdge
{
    // 页面优先的宿主快捷键（Ctrl+H 历史、Ctrl+D 收藏、Ctrl+J 下载……）。
    //
    // 焦点在网页内容里时，这些组合先放行给页面：页面 JS 调用 preventDefault()
    // 就是它接管（编辑器里的 Ctrl+H 批量替换、Ctrl+D 选中下一个匹配）；页面没拦，
    // 由注入脚本回传 neHostKey 消息，宿主再执行自己的动作。
    //
    // 内核自带的刷新/缩放/全屏/DevTools/前进后退（F5、Ctrl+R、Ctrl+F5、Ctrl+±/0、
    // F11、F12、Alt+←/→、Esc）不在表里，保持浏览器级行为。
    public static class HostKeys
    {
        // 与 MainWindow.HandleShortcut 的 ctrl 分支保持一一对应：
        // 同一组键，同样的 Shift 条件，避免「页面优先表」和实际动作表漂移。
        public static bool IsPagePriority(Key key, ModifierKeys modifiers)
        {
            var ctrl = (modifiers & ModifierKeys.Control) == ModifierKeys.Control;
            var shift = (modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            if (!ctrl) return false;
            if (key == Key.T) return true;            // Ctrl+T / Ctrl+Shift+T
            if (key == Key.W) return true;
            if (key == Key.D) return !shift;
            if (key == Key.H) return !shift;
            if (key == Key.O) return shift;
            if (key == Key.J) return !shift;
            if (key == Key.L) return true;            // Ctrl+L / Ctrl+Shift+L
            if (key == Key.Tab) return true;
            if (key == Key.M) return shift;
            if (key >= Key.D1 && key <= Key.D9) return true;
            return false;
        }

        // 生成给 JS 的规则名（"Ctrl+H" / "Ctrl+Shift+T"）。只枚举 Ctrl 与 Ctrl+Shift
        // 两种修饰组合；带 Alt 的组合极少见，仍由宿主直接处理。
        public static string[] Rules()
        {
            var list = new List<string>();
            foreach (var key in PriorityKeys())
            {
                var name = KeyName(key);
                if (IsPagePriority(key, ModifierKeys.Control)) list.Add("Ctrl+" + name);
                if (IsPagePriority(key, ModifierKeys.Control | ModifierKeys.Shift))
                    list.Add("Ctrl+Shift+" + name);
            }
            return list.ToArray();
        }

        private static IEnumerable<Key> PriorityKeys()
        {
            yield return Key.T;
            yield return Key.W;
            yield return Key.D;
            yield return Key.H;
            yield return Key.O;
            yield return Key.J;
            yield return Key.L;
            yield return Key.Tab;
            yield return Key.M;
            for (var key = Key.D1; key <= Key.D9; key++) yield return key;
        }

        private static string KeyName(Key key)
        {
            if (key >= Key.D0 && key <= Key.D9)
                return ((char)('0' + (key - Key.D0))).ToString();
            if (key == Key.Tab) return "Tab";
            return key.ToString();
        }

        public static bool TryParse(string combo, out Key key, out ModifierKeys modifiers)
        {
            key = Key.None;
            modifiers = ModifierKeys.None;
            if (string.IsNullOrEmpty(combo)) return false;
            var parts = combo.Split('+');
            if (parts.Length < 2) return false;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                switch (parts[i])
                {
                    case "Ctrl": modifiers |= ModifierKeys.Control; break;
                    case "Shift": modifiers |= ModifierKeys.Shift; break;
                    case "Alt": modifiers |= ModifierKeys.Alt; break;
                    default: return false;
                }
            }
            var name = parts[parts.Length - 1];
            if (name == "Tab") { key = Key.Tab; return true; }
            if (name.Length != 1) return false;
            var c = name[0];
            if (c >= '0' && c <= '9')
            {
                key = (Key)((int)Key.D0 + (c - '0'));
                return true;
            }
            if (c >= 'A' && c <= 'Z')
            {
                key = (Key)Enum.Parse(typeof(Key), c.ToString());
                return true;
            }
            return false;
        }

        public static string NewToken()
        {
            var bytes = new byte[16];
            using (var rng = new System.Security.Cryptography.RNGCryptoServiceProvider())
                rng.GetBytes(bytes);
            var text = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) text.Append(b.ToString("x2"));
            return text.ToString();
        }

        // 注入到每个文档的脚本：只监听宿主快捷键表里的组合，等本轮事件分发结束后
        // 看页面有没有 preventDefault，没有才把组合回传给宿主。
        public static string Script(string token)
        {
            var rules = new StringBuilder();
            foreach (var rule in Rules())
            {
                if (rules.Length > 0) rules.Append(",");
                rules.Append("'").Append(rule).Append("':1");
            }
            return "(function(){" +
                   "try{if(window.__neHostKeys)return;Object.defineProperty(window,'__neHostKeys',{value:1});}catch(e){}" +
                   "var post=window.chrome&&window.chrome.webview&&window.chrome.webview.postMessage" +
                   "?window.chrome.webview.postMessage.bind(window.chrome.webview):null;" +
                   "if(!post)return;" +
                   "var rules={" + rules + "};" +
                   "var token='" + token + "';" +
                   "function keyName(code){" +
                     "if(!code)return '';" +
                     "if(code.length===4&&code.indexOf('Key')===0)return code.charAt(3);" +
                     "if(code.length===6&&code.indexOf('Digit')===0)return code.charAt(5);" +
                     "if(code==='Tab')return 'Tab';" +
                     "return '';" +
                   "}" +
                   "function comboOf(e){" +
                     "if(!e.ctrlKey)return '';" +
                     "var k=keyName(e.code||'');if(!k)return '';" +
                     "return (e.shiftKey?'Ctrl+Shift+':'Ctrl+')+k;" +
                   "}" +
                   "window.addEventListener('keydown',function(e){" +
                     "var combo=comboOf(e);" +
                     "if(!combo||!rules[combo])return;" +
                     "setTimeout(function(){" +
                       "if(e.defaultPrevented)return;" +
                       "try{post({neHostKey:combo,token:token});}catch(_){}" +
                     "},0);" +
                   "},false);" +
                   "})();";
        }
    }
}
