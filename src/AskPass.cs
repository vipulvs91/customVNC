using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace CustomVnc;

// The small window that asks what ssh wants to know: a password, a key passphrase, or whether to trust
// a new computer. ssh starts this app with the question as its argument and reads the answer from stdout.
class AskPass : Window
{
    public const string Variable = "CUSTOMVNC_ASKPASS";
    readonly TextBox answer = new() { PasswordChar = '•' };

    public AskPass(string question)
    {
        bool yesNo = question.Contains("(yes/no");
        Title = "customVNC: SSH sign-in";
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var ok = new Button { Content = yesNo ? "Yes, trust it" : "OK", IsDefault = !yesNo };
        var cancel = new Button { Content = yesNo ? "No" : "Cancel", IsCancel = true };
        ok.Click += (_, _) => Finish(yesNo ? "yes" : answer.Text ?? "");
        cancel.Click += (_, _) => Close();
        answer.IsVisible = !yesNo;
        Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12, MinWidth = 380,
            Children =
            {
                new TextBlock { Text = question.Trim(), TextWrapping = TextWrapping.Wrap, MaxWidth = 520 },
                answer,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } }
            }
        };
        Program.ExitCode = 1;    // unless there is an answer, ssh should give up
        Opened += (_, _) => { Activate(); if (!yesNo) answer.Focus(); };
    }

    void Finish(string text)
    {
        Console.Out.WriteLine(text);
        Console.Out.Flush();
        Program.ExitCode = 0;
        Close();
    }
}
