using System;
using System.Collections.Generic;

namespace HumbleLibrary.Models
{
    /// <summary>
    /// One page of the Purchased tab on Humble's redesigned library (2026), as returned by the
    /// "filterUserLibrary" server action.
    /// </summary>
    public class LibraryPage
    {
        public class Pagination
        {
            public int page;
            public int totalPages;
            public int totalDocs;
        }

        public List<LibraryItem> results;
        public Pagination pagination;
        public bool success;
    }

    /// <summary>
    /// One Purchased-tab result. Only the fields the import needs are read; keys and download links are not.
    /// </summary>
    public class LibraryItem
    {
        public const string ContentEntitlement = "content-entitlement";
        public const string DrmFreeType = "download_drm_free";

        /// <summary>Entitlement id; the content page is /home/library/content/{id}.</summary>
        public string id;
        public string title;
        /// <summary>Bundle or store name, or "$undefined".</summary>
        public string subTitle;
        /// <summary>content-entitlement or entitlement-group (a Choice month with picks left).</summary>
        public string itemType;
        /// <summary>download_drm_free, steam, gog, epic, ...</summary>
        public string type;
        /// <summary>The product, the same for every owner.</summary>
        public string contentId;
        public string productEntitlementId;

        /// <summary>Download platforms (windows, mac, linux, ebook, ...), read from the content page.</summary>
        public List<string> platforms;

        public bool IsDrmFree =>
            string.Equals(itemType, ContentEntitlement, StringComparison.Ordinal) &&
            string.Equals(type, DrmFreeType, StringComparison.Ordinal);

        public bool IsKey =>
            string.Equals(itemType, ContentEntitlement, StringComparison.Ordinal) &&
            !string.IsNullOrEmpty(type) &&
            !string.Equals(type, DrmFreeType, StringComparison.Ordinal);

        public string Bundle => subTitle == null || subTitle.StartsWith("$", StringComparison.Ordinal) ? null : subTitle;
    }
}
