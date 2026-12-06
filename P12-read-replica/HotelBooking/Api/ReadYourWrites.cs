using System.Globalization;

namespace HotelBooking.Api;

// P12: read your own writes. After a guest books or cancels, her reads go to the primary for a few
// seconds, because the replica may not have her change yet. Everybody else keeps reading the replica.
//
// The note is a cookie on the guest's side, not a list in this process: it comes back with her next
// request to whichever copy of the app answers it (P09 runs two), and it ends with her device. On her
// laptop she has no cookie and reads the replica like everybody else.
public class ReadYourWrites(TimeProvider clock, TimeSpan window)
{
    public const string CookieName = "hotel-wrote-at";

    // The largest time a cookie can name; anything larger is not a time this server wrote.
    private static readonly long LatestMs = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    // Called after a booking or a cancel has been committed on the primary: the time, in milliseconds.
    public void Remember(HttpResponse response) =>
        response.Cookies.Append(CookieName, clock.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            new CookieOptions { MaxAge = window, HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/" });

    // The primary while her note is younger than the window, the replica otherwise. A note this server
    // cannot read is no note: the worst a forged cookie can do is send its own reads to the primary.
    public ReadFrom Choose(HttpRequest request)
    {
        if (!request.Cookies.TryGetValue(CookieName, out var text)
            || !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var wroteAtMs)
            || wroteAtMs > LatestMs)
            return ReadFrom.Replica;

        var age = clock.GetUtcNow() - DateTimeOffset.FromUnixTimeMilliseconds(wroteAtMs);
        return age < window ? ReadFrom.Primary : ReadFrom.Replica;
    }
}
