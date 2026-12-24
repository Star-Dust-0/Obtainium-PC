using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ObtainiumPC.Pages
{
    /// <summary>
    /// Tracks the live top-level pages. They are cached (NavigationCacheMode="Required") so that
    /// switching tabs does not rebuild a native tree each time, but a cached page keeps the
    /// literals of the language it was built in: a language switch has to reach every cached page,
    /// not only the one on screen. The registry holds weak references, so a dropped page is not
    /// kept alive by it.
    /// </summary>
    internal static class PageCacheRegistry
    {
        private static readonly object Gate = new();
        private static readonly List<WeakReference<Page>> Live = new();

        internal static void Register(Page page)
        {
            lock (Gate)
            {
                Live.RemoveAll(w => !w.TryGetTarget(out _));
                Live.Add(new WeakReference<Page>(page));
            }
        }

        /// Translates every live page in place. Localizer remembers each element's original
        /// literal, so re-applying is idempotent and reversible (en -> ar -> en).
        internal static void ApplyLocalizationToAll()
        {
            foreach (var page in Snapshot())
            {
                try { Services.Localization.Localizer.Apply(page); }
                catch (Exception ex) { Services.Logging.AppLogger.Warn("Localizing a cached page failed", ex); }
            }
        }

        /// Drops the live pages from the Frame cache for a re-navigation: a "Required" page
        /// survives Frame.CacheSize = 0, so the page itself has to be taken out of the cache.
        /// Returns the pages whose cache mode has to be restored afterwards.
        internal static List<Page> DisableCaching()
        {
            var pages = Snapshot();
            foreach (var page in pages)
            {
                try { page.NavigationCacheMode = NavigationCacheMode.Disabled; }
                catch (Exception ex) { Services.Logging.AppLogger.Warn("Dropping a cached page failed", ex); }
            }
            return pages;
        }

        internal static void RestoreCaching(List<Page> pages)
        {
            foreach (var page in pages)
            {
                try { page.NavigationCacheMode = NavigationCacheMode.Required; }
                catch (Exception ex) { Services.Logging.AppLogger.Warn("Restoring a cached page failed", ex); }
            }
        }

        private static List<Page> Snapshot()
        {
            var pages = new List<Page>();
            lock (Gate)
            {
                Live.RemoveAll(w => !w.TryGetTarget(out _));
                foreach (var w in Live)
                    if (w.TryGetTarget(out var p)) pages.Add(p);
            }
            return pages;
        }
    }
}
