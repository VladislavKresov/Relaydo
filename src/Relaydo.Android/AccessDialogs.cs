using System;
using Android.App;
using Android.Graphics;
using Android.Text;
using Android.Text.Style;
using Android.Util;
using Android.Widget;
using Locale = global::Relaydo.Locale;

namespace Relaydo.Android;

/// Local consent is rendered separately from Android's system projection prompt.
internal static class AccessDialogs
{
    internal static AlertDialog Prompt(MainActivity activity, string title, string name, string deviceCode,
        string detail, bool canRemember, string confirm, Action<bool> accept, Action reject)
    {
        int style = Locale.IsDark ? Resource.Style.RelaydoPromptDark : Resource.Style.RelaydoPromptLight;
        var builder = new AlertDialog.Builder(activity, style);
        var context = builder.Context!;
        string code = Locale.Text("Код устройства  ","Device code  ") + deviceCode;
        var message = new SpannableString(name + "\n" + code + "\n\n" + detail);
        message.SetSpan(new StyleSpan(TypefaceStyle.Bold),0,name.Length,SpanTypes.ExclusiveExclusive);
        message.SetSpan(new RelativeSizeSpan(1.09f),0,name.Length,SpanTypes.ExclusiveExclusive);
        int start = name.Length + 1;
        message.SetSpan(new RelativeSizeSpan(.86f),start,start + code.Length,SpanTypes.ExclusiveExclusive);
        using var accent = new TypedValue();
        if (context.Theme!.ResolveAttribute(global::Android.Resource.Attribute.ColorAccent,accent,true))
            message.SetSpan(new ForegroundColorSpan(new Color(accent.Data)),start,start + code.Length,SpanTypes.ExclusiveExclusive);

        var always = new CheckBox(context)
        {
            Text = Locale.Text("Всегда разрешать без запроса Relaydo","Always allow without asking in Relaydo")
        };
        always.SetTextSize(ComplexUnitType.Sp,14);
        if (canRemember)
        {
            int inset = (int)(20 * context.Resources!.DisplayMetrics!.Density);
            var row = new FrameLayout(context);
            row.SetPadding(inset,0,inset,0);
            row.AddView(always);
            builder.SetView(row);
        }
        var dialog = builder.SetTitle(title)!
            .SetMessage(message)!
            .SetNegativeButton(Locale.Text("Отклонить","Decline"),(_,_) => reject())!
            .SetPositiveButton(confirm,(_,_) => accept(always.Checked))!
            .Create()!;
        dialog.CancelEvent += (_,_) => reject();
        return dialog;
    }

    internal static AlertDialog Indicator(MainActivity activity, string name, Action stop)
    {
        var dialog = new AlertDialog.Builder(activity, Locale.IsDark ? Resource.Style.RelaydoSharingDark : Resource.Style.RelaydoSharingLight)
            .SetTitle(Locale.Text("Идёт показ экрана","Sharing your screen"))!
            .SetMessage(name)!
            .SetPositiveButton(Locale.Text("Остановить для всех","Stop for everyone"),(_,_) => stop())!
            .Create()!;
        dialog.CancelEvent += (_,_) => stop();
        return dialog;
    }
}
