using EssentialCSharp.Web.Areas.Identity.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace EssentialCSharp.Web.Tests.Identity;

public class RegistrationBrowserBindingTests
{
    private readonly RegistrationBrowserBinding _Binding =
        new(new EphemeralDataProtectionProvider(), Options.Create(new DataProtectionTokenProviderOptions()));

    private string IssuedCookieValue(string userId)
    {
        DefaultHttpContext issuing = new();
        _Binding.Issue(issuing, userId);
        string setCookie = issuing.Response.Headers.SetCookie.ToString();
        string prefix = RegistrationBrowserBinding.CookieName + "=";
        int start = setCookie.IndexOf(prefix, StringComparison.Ordinal) + prefix.Length;
        int end = setCookie.IndexOf(';', start);
        return setCookie[start..(end < 0 ? setCookie.Length : end)];
    }

    private static DefaultHttpContext RequestWithCookie(string value)
    {
        DefaultHttpContext context = new();
        context.Request.Headers.Cookie = $"{RegistrationBrowserBinding.CookieName}={value}";
        return context;
    }

    [Test]
    public async Task Cookie_IsBoundToTheAccountItWasIssuedFor()
    {
        string value = IssuedCookieValue("user-a");

        await Assert.That(_Binding.IsBoundTo(RequestWithCookie(value), "user-a")).IsTrue();
    }

    [Test]
    public async Task Cookie_IsNotBoundToAnotherAccount()
    {
        string value = IssuedCookieValue("user-a");

        await Assert.That(_Binding.IsBoundTo(RequestWithCookie(value), "user-b")).IsFalse();
    }

    [Test]
    public async Task Cookie_DoesNotCarryTheAccountId()
    {
        // The value is the same size for every account, so it reveals nothing about which account it is for.
        string forA = IssuedCookieValue("user-a");
        string forLongerId = IssuedCookieValue(Guid.NewGuid().ToString());

        await Assert.That(forLongerId.Length).IsEqualTo(forA.Length);
    }

    [Test]
    public async Task ATamperedOrMissingCookie_IsNotBound()
    {
        string value = IssuedCookieValue("user-a");
        string tampered = value[..^2] + (value[^2] == 'A' ? "B" : "A") + value[^1];

        using (Assert.Multiple())
        {
            await Assert.That(_Binding.IsBoundTo(RequestWithCookie(tampered), "user-a")).IsFalse();
            await Assert.That(_Binding.IsBoundTo(new DefaultHttpContext(), "user-a")).IsFalse();
            await Assert.That(_Binding.IsBoundTo(RequestWithCookie(value), string.Empty)).IsFalse();
        }
    }
}
