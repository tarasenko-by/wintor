using Windows.Security.Credentials;

namespace Wintor.App.Services;

/// <summary>
/// The proxy's password, in the store Windows has for passwords. It is never in settings.json: people send that file
/// along with a bug report. Uninstalling Wintor leaves it there, unlike the settings; an empty password removes it.
/// </summary>
public static class ProxyPassword
{
    private const string Resource = "Wintor SOCKS5 proxy";

    // The user name is in the settings; this only names the entry.
    private const string Entry = "proxy";

    /// <summary>The password, or an empty one if there is none or Windows does not give it out: the proxy then refuses us.</summary>
    public static string Load()
    {
        if (Demo.IsOn)
        {
            return "";
        }

        try
        {
            PasswordCredential? credential = new PasswordVault().RetrieveAll().FirstOrDefault(c => c.Resource == Resource);
            credential?.RetrievePassword();
            return credential?.Password ?? "";
        }
        catch (Exception ex)
        {
            Log.Write("proxy", "Could not read the proxy's password", ex);
            return "";
        }
    }

    /// <summary>Returns false when Windows did not take it: it is then forgotten when Wintor quits.</summary>
    public static bool Save(string password)
    {
        if (Demo.IsOn)
        {
            return true;
        }

        try
        {
            var vault = new PasswordVault();
            foreach (PasswordCredential old in vault.RetrieveAll().Where(c => c.Resource == Resource))
            {
                vault.Remove(old);
            }

            if (password.Length > 0)
            {
                vault.Add(new PasswordCredential(Resource, Entry, password));
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Write("proxy", "Could not keep the proxy's password", ex);
            return false;
        }
    }
}
