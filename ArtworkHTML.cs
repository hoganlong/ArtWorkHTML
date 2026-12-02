#pragma warning disable CA2249 

using Microsoft.Extensions.Configuration;
using Npgsql;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Amazon.S3;
using Amazon.S3.Model;
using System.Security.Cryptography.X509Certificates;


namespace ArtWorkHTML;

using System;
using System.Collections.Generic;

// Extension methods must be defined in a static class
public static class DictionaryExtensions
{
    /// <summary>
    /// Gets the value associated with the specified key, or creates and adds a new value if the key does not exist.
    /// </summary>
    /// <typeparam name="TKey">The type of the keys in the dictionary.</typeparam>
    /// <typeparam name="TValue">The type of the values in the dictionary.</typeparam>
    /// <param name="dictionary">The dictionary to extend.</param>
    /// <param name="key">The key of the value to get or add.</param>
    /// <returns>The value associated with the key.</returns>
    public static TValue GetOrCreate<TKey, TValue>(this IDictionary<TKey, TValue> dictionary, TKey key)
        where TValue : new() // Constrains TValue to have a parameterless constructor
    {
        if (!dictionary.TryGetValue(key, out TValue? ret) || ret == null) // A safer way to access values than using the indexer directly
        {
            ret = new TValue();
            dictionary[key] = ret;
        }
        return ret!;
    }
}


public static class NullExtensions
{
    public static IEnumerable<T> NotNull<T>(this IEnumerable<T?> enumerable) where T : class
    {
        return enumerable.Where(e => e != null).Select(e => e!);
    }
}

public partial class ArtworkHTML
{
  private readonly string _connectionString;
  private readonly string _outputDirectory;
  private readonly Dictionary<string, int> _errorCounts = new();
  private int _polaroidCount = 0;
  private int _scansCount = 0;
  private int _dateNotEnteredCount = 0;
  private int _dateUnknownCount = 0;
  public bool DbSketchOnly { get; set; } = false;
  private static readonly string _version =
    System.Reflection.Assembly.GetExecutingAssembly()
      .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()
      ?.InformationalVersion.Split('+')[0] ?? "";

  // -----------------------------------------------------------------------
  // SEO / social metadata
  // -----------------------------------------------------------------------
  public const string SiteBaseUrl = "https://archive.keithlong.com/";   // trailing slash
  private const string SiteName = "Keith Long Archive";
  private const string SiteAuthor = "Keith Long";                        // the artist (creator)
  private const string SiteDefaultDescription =
    "The Keith Long Archive — the catalogued works of artist Keith Long: paintings, drawings, "
    + "sculpture, jewelry, collage, and sketchbooks.";
  // Default social-share (Open Graph / Twitter) image, absolute URL. Used on every
  // page unless a page passes its own ogImage.
  private static readonly string SiteDefaultOgImage = ImageBaseUrl + "jpg/_U1A3523_20122W11.jpg";

  // Meta description length targets. Bing Webmaster Tools flags descriptions as
  // "too short" and recommends 150-160 characters; search results truncate past
  // ~160. Indexable pages under MetaDescMin are listed at the end of a full run.
  private const int MetaDescMin = 110;
  private const int MetaDescMax = 160;
  private readonly List<string> _shortDescriptions = new();

  // Collapses whitespace and fits a description to MetaDescMax: prefer ending on a
  // whole sentence (if that still leaves at least MetaDescMin), otherwise cut at
  // a word boundary and add an ellipsis.
  private static string FitDescription(string s)
  {
    s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();
    if (s.Length <= MetaDescMax) return s;
    var head = s[..MetaDescMax];
    var sentenceEnd = head.LastIndexOf(". ", StringComparison.Ordinal);
    if (sentenceEnd + 1 >= MetaDescMin) return head[..(sentenceEnd + 1)];
    var space = head[..(MetaDescMax - 1)].LastIndexOf(' ');
    return head[..space].TrimEnd(',', ';', ':', '—', '-', ' ') + "…";
  }

  // "1965–2024", "1982", or "" for an empty set. Pass only real years (callers
  // filter out the 1899/1900 placeholders).
  private static string YearRange(IEnumerable<int> years)
  {
    var list = years.ToList();
    if (list.Count == 0) return "";
    int lo = list.Min(), hi = list.Max();
    return lo == hi ? lo.ToString() : $"{lo}–{hi}";
  }

  // Root-relative paths of indexable pages, collected as headers are built (see
  // GetHtmlHeader) and written out by GenerateSitemapAndRobots.
  private readonly List<string> _sitemapPaths = new();

  // Attribute-safe escaping for single-quoted HTML attributes (handles apostrophes
  // like "Keith Long's", which plain EscapeHtml may leave unescaped).
  private static string EscapeAttr(string? s) =>
    (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
             .Replace("\"", "&quot;").Replace("'", "&#39;");

  // -----------------------------------------------------------------------
  // Type code descriptions — update the values here to replace placeholders
  // -----------------------------------------------------------------------
  private static readonly Dictionary<string, string> TypeDescriptions = new(StringComparer.OrdinalIgnoreCase)
  {
    {"W",	"Wall hanging sculpture"},
    {"D",	"Drawing"},
    {"S",	"Sculpture (non-wall)"},
    {"C",	"Canvas"},
    {"J",	"Jewelry"},
    {"P",	"Painting (non-canvas)"},
    {"B",	"Broach"},
    {"N",	"Necklace"},
    {"T",	"Study / Sketch"},
    {"L",	"Collage"}
    // Add entries as needed; any code not listed falls back to "Description {code}"
  };

  private string GetTypeDescription(string? typeCode)
  {
    if (string.IsNullOrEmpty(typeCode)) return "";
    return TypeDescriptions.TryGetValue(typeCode, out var desc) ? desc : $"Description {typeCode}";
  }

  private static readonly Dictionary<string, string> TypeTags = new(StringComparer.OrdinalIgnoreCase)
  {
    {"W", "Wall-Hanging-Sculpture"},
    {"D", "Drawing"},
    {"S", "Sculpture-NonWall"},
    {"C", "Canvas"},
    {"J", "Jewelry"},
    {"P", "Painting-NonCanvas"},
    {"B", "Broach"},
    {"N", "Necklace"},
    {"T", "Study-Sketch"},
    {"L", "Collage"}
  };

  private string GetTypeTag(string? typeCode)
  {
    if (string.IsNullOrEmpty(typeCode)) return "none";
    return TypeTags.TryGetValue(typeCode, out var tag) ? tag : "none";
  }

  // Per-type artwork pages — add an entry here to generate a new filtered
  // page (e.g. artwork-canvas.html). TypeCodes lists which artwork.type codes
  // feed into the page; multiple codes are combined onto one page.
  // Noun is the plural phrase used in the page's meta description.
  private record ArtworkTypePage(string FileName, string Title, string[] TypeCodes, string Noun);

  private static readonly List<ArtworkTypePage> ArtworkTypePages = new()
  {
    new("artwork-canvas.html",             "Canvas",                 new[] { "C" }, "paintings on canvas"),
    new("artwork-collage.html",            "Collage",                new[] { "L" }, "collages"),
    new("artwork-drawing.html",            "Drawing",                new[] { "D" }, "drawings"),
    new("artwork-jewelry.html",            "Jewelry",                new[] { "B", "N", "J" }, "brooches, necklaces, and other jewelry"),
    new("artwork-painting-noncanvas.html", "Painting (Non-Canvas)",  new[] { "P" }, "paintings on supports other than canvas"),
    new("artwork-sculpture-nonwall.html",  "Sculpture (Non-Wall)",   new[] { "S" }, "freestanding sculptures"),
    new("artwork-study-sketch.html",       "Study / Sketch",         new[] { "T" }, "studies and sketches"),
    new("artwork-wall-sculpture.html",     "Wall Hanging Sculptures", new[] { "W" }, "wall-hanging sculptures"),
  };

  private static string MakeTag(string? s)
  {
    if (string.IsNullOrEmpty(s)) return "";
    return s.Replace(" ", "-").Replace(",", "").Replace("'", "").Replace("\"", "").Trim('-');
  }

  // ---------------------------------------------------------------------------
  // Email obfuscation. Cloudflare-style XOR, but with a twist: the XOR key is
  // (first blob byte) XOR (last blob byte) — two salts — instead of the standard
  // cf-email scheme where the key IS the first byte. That breaks the off-the-shelf
  // de-obfuscators/scrapers that hard-code key = byte[0], while a real JS-running
  // browser decodes it fine. Blob layout (hex): [A][cipher...][B] where A and B are
  // derived from the address, key = A^B (forced non-zero), cipher[i] = email[i]^key.
  // NOTE: only defeats non-JS scrapers; a JS-executing scraper still resolves it.
  // ---------------------------------------------------------------------------
  // The salts are derived from the address rather than drawn at random, so the same
  // address always produces the same blob. Randomising them bought no protection —
  // the decoder recovers the key from the blob itself (key = A^B), so a JS-running
  // scraper is unaffected either way — but it made every page's bytes differ on every
  // generate (the alpha banner puts an email link on every page), which defeated the
  // sitemap's content-change detection and re-dated all 243 URLs each run.
  private static string ObfuscateEmail(string email)
  {
    var data = System.Text.Encoding.UTF8.GetBytes(email);
    var digest = SHA256.HashData(data);
    int key = (digest[0] % 255) + 1;    // 1..255, never 0 -> always obfuscated
    int a = digest[1];                  // leading salt
    int b = a ^ key;                    // trailing salt; a ^ b == key
    var sb = new System.Text.StringBuilder((data.Length + 2) * 2);
    sb.Append(a.ToString("x2"));
    foreach (var d in data) sb.Append((d ^ key).ToString("x2"));
    sb.Append(b.ToString("x2"));
    return sb.ToString();
  }

  // Renders an <a> that JS turns into a real mailto link. Without JS only the
  // fallback text shows and the address is NOT recoverable from the HTML.
  private string ObfuscatedEmailLink(string email, string fallback = "email address (enable JavaScript)")
  {
    return $"<a class='eml' href='#' data-eml='{ObfuscateEmail(email)}'>{EscapeHtml(fallback)}</a>";
  }

  // Decoder injected once per page (via the footer). Recovers every a.eml using
  // key = firstByte ^ lastByte, then decodes the middle bytes.
  private static string GetEmailDecoderScript()
  {
    return @"(function(){
  document.querySelectorAll('a.eml').forEach(function(a){
    var h=a.getAttribute('data-eml')||'';
    if(h.length<6||h.length%2!==0){return;}
    var n=h.length/2;
    var key=parseInt(h.substr(0,2),16)^parseInt(h.substr(h.length-2,2),16);
    var s='';
    for(var i=1;i<n-1;i++){s+=String.fromCharCode(parseInt(h.substr(i*2,2),16)^key);}
    a.href='mailto:'+s; a.textContent=s; a.classList.remove('eml');
  });
})();";
  }

  private static string GetTagsScript()
  {
    return @"(function() {
  var activeTags = new Set();
  var params = new URLSearchParams(window.location.search);
  (params.get('tag') || '').split(',').forEach(function(t) { t=t.trim().toLowerCase(); if(t) activeTags.add(t); });
  (params.get('show') || '').split(',').forEach(function(t) { t=t.trim().toLowerCase(); if(t) activeTags.add(t); });
  var tagtitleValues = (params.get('tagtitle') || '').split(',').map(function(t){ return t.trim(); }).filter(function(t){ return t; });
  tagtitleValues.forEach(function(t) { activeTags.add(t.toLowerCase()); });
  params.forEach(function(val, key) { if(val.toLowerCase()==='true') activeTags.add(key.toLowerCase()); });
  var hash = window.location.hash.replace('#','').trim().toLowerCase();
  if(hash) activeTags.add(hash);
  var cookieMatch = document.cookie.match(/(?:^|;\s*)TAGS=([^;]*)/);
  if(cookieMatch) cookieMatch[1].split(',').forEach(function(t){ t=t.trim().toLowerCase(); if(t) activeTags.add(t); });

  // Date filters: d:M/D/Y, with * as a wildcard in any component. Examples:
  //   show=d:*/*/2020   everything dated in 2020
  //   show=d:1/*/*      every January, any day, any year
  //   show=d:1/1/*      every January 1st
  // Matched against each gallery item's data-date (YYYY-MM-DD), which is emitted only
  // for items with a real date (see DateAttr). Several d: filters, or a d: filter
  // alongside plain tags, are OR-ed together the same way plain tags already are.
  var datePatterns = [];
  var dateTags = [];
  activeTags.forEach(function(t) { if (t.slice(0, 2) === 'd:') dateTags.push(t); });
  dateTags.forEach(function(t) {
    activeTags.delete(t);                 // it is a filter, not a literal tag to match
    var parts = t.slice(2).split('/');
    if (parts.length === 3) datePatterns.push(parts);
  });
  function datePartMatches(pat, val) {
    return pat === '*' || Number(pat) === Number(val);   // tolerates 01 vs 1
  }
  function matchesDateFilter(item) {
    if (!datePatterns.length) return false;
    var iso = (item.getAttribute('data-date') || '').split('-');
    if (iso.length !== 3) return false;
    return datePatterns.some(function(q) {
      return datePartMatches(q[0], iso[1])    // month
          && datePartMatches(q[1], iso[2])    // day
          && datePartMatches(q[2], iso[0]);   // year
    });
  }

  // No filter supplied at all (no tag/show/tagtitle/d:, no #hash, no TAGS cookie) means
  // show everything — i.e. the bare URL behaves like ?show=all. Every filterable page
  // canonicalises to itself with the query string stripped, so the URL search engines
  // actually index must not render an empty gallery. Any explicit filter still filters.
  var hasAll = activeTags.has('all') || (activeTags.size === 0 && datePatterns.length === 0);
  window._tagState = { activeTags: activeTags, hasAll: hasAll, datePatterns: datePatterns };
  var back = params.get('back');
  var backlabel = params.get('backlabel');
  if (back || backlabel) {
    document.addEventListener('DOMContentLoaded', function() {
      var link = document.getElementById('back-link');
      if (link) {
        if (back) link.href = back;
        if (backlabel) link.textContent = '\u2190 ' + backlabel;
      }
    });
  }
  document.addEventListener('DOMContentLoaded', function() {
    var titleEl = document.getElementById('page-title');
    var banner = document.getElementById('tag-title');
    if (tagtitleValues.length > 0) {
      if (banner) { banner.textContent = tagtitleValues.join(' & '); banner.style.display = ''; }
      if (titleEl) titleEl.textContent = 'Artwork - ' + tagtitleValues.join(' & ');
      var rows = document.querySelectorAll('.page-controls-row');
      var hoverRow = null;
      rows.forEach(function(row) {
        if (row.querySelector('#type-filter-checkboxes')) row.style.display = 'none';
        if (row.querySelector('#chk-image-hover')) hoverRow = row;
      });
      var pageControls = document.querySelector('.page-controls');
      if (pageControls) pageControls.style.display = 'none';
      if (hoverRow && banner) banner.insertAdjacentElement('afterend', hoverRow);
    } else if (activeTags.size > 0 && !hasAll) {
      if (titleEl) titleEl.textContent = 'Artwork';
    }
  });
  function updateSeriesButtons() {
    document.querySelectorAll('.series-tag-btn').forEach(function(btn) {
      var tag = (btn.getAttribute('data-series-tag') || '').toLowerCase();
      btn.style.display = (tag && activeTags.has(tag)) ? 'none' : '';
    });
  }
  document.addEventListener('DOMContentLoaded', function() {
    document.querySelectorAll('.gallery-item').forEach(function(item) {
      if(hasAll) { item.classList.add('tag-active'); return; }
      if(matchesDateFilter(item)) { item.classList.add('tag-active'); return; }
      var allTagText = Array.from(item.querySelectorAll('my-tags, my-hidden-tags')).map(function(el){ return el.textContent; }).join(',');
      var itemTags = allTagText.split(',').map(function(t){ return t.trim().toLowerCase(); }).filter(function(t){ return t; });
      for(var i=0; i<itemTags.length; i++) {
        if(activeTags.has(itemTags[i])) { item.classList.add('tag-active'); break; }
      }
    });
    updateSeriesButtons();
  });
  window._filterToTag = function(tag) {
    tag = tag.toLowerCase();
    activeTags.clear();
    activeTags.add(tag);
    hasAll = false;
    datePatterns = [];        // clicking a tag replaces any date filter from the URL
    document.querySelectorAll('.gallery-item').forEach(function(item) {
      item.classList.remove('tag-active');
      var allTagText = Array.from(item.querySelectorAll('my-tags, my-hidden-tags')).map(function(el){ return el.textContent; }).join(',');
      var itemTags = allTagText.split(',').map(function(t){ return t.trim().toLowerCase(); }).filter(function(t){ return t; });
      for(var i=0; i<itemTags.length; i++) {
        if(activeTags.has(itemTags[i])) { item.classList.add('tag-active'); break; }
      }
    });
    updateSeriesButtons();
  };
})();";
  }

  // -----------------------------------------------------------------------
  // Shared client-side scripts
  //
  // Anything used by more than one page is written to its own .js file and pulled
  // in with <script src>, the way lightbox.js already was. Inlining meant a
  // one-line edit to a shared script changed the bytes of every page carrying it
  // (91 pages for the tag filter, all of them for the email decoder), which
  // re-dated every one of those URLs in sitemap.xml and made browsers re-download
  // the same code once per page instead of caching it once for the whole site.
  //
  // Page-specific scripts (admin gate, help finder, statistics tabs, the home
  // page's split button) stay inline — they have no other page to share with.
  // -----------------------------------------------------------------------
  private const string TagsScriptFile = "tags.js";
  private const string EmailScriptFile = "email.js";
  private const string KeysScriptFile = "keys.js";
  private const string TypeFilterScriptFile = "typefilter.js";
  private const string ThumbsScriptFile = "thumbs.js";

  // pathPrefix is "../" for pages written into a sub-folder (sketchbooks/, hide/, photo/).
  private static string SharedScriptTag(string file, string pathPrefix = "") =>
    $"<script src='{pathPrefix}{file}'></script>";

  // Keyboard shortcuts for the gallery pages. Was duplicated inline in five places
  // with drifting indentation, and the scans copy had lost the 'p' binding. The
  // optional-chaining calls simply no-op on a page that lacks a given checkbox.
  private static string GetKeyboardShortcutsScript()
  {
    return @"document.addEventListener('keydown', function(e) {
    if (e.target.tagName === 'INPUT' || e.target.tagName === 'TEXTAREA') return;
    if (e.key === 'z' || e.key === 'Z') document.getElementById('chk-image-hover')?.click();
    if (e.key === 'p' || e.key === 'P') document.getElementById('chk-thumb-hover')?.click();
    if (e.key === 't' || e.key === 'T') window.scrollTo({ top: 0, behavior: 'smooth' });
});";
  }

  // Thumbnail sizing + hover preview. applyThumbSize is called from inline onload=
  // attributes on the thumbnails, so this must still be emitted ahead of the gallery
  // markup (it is — the same position the inline block occupied).
  private static string GetThumbsScript()
  {
    return @"function applyThumbSize(img) {
    if (img.naturalWidth > img.naturalHeight * 1.4) {
        img.style.width = Math.min(Math.round(40 * img.naturalWidth / img.naturalHeight), 220) + 'px';
    }
    if (img.naturalHeight > img.naturalWidth * 1.4) {
        var largeSrc = img.dataset.largeSrc;
        if (largeSrc && img.src !== largeSrc) {
            img.src = largeSrc;
            return;
        }
        img.style.height = Math.min(Math.round(40 * img.naturalHeight / img.naturalWidth), 120) + 'px';
    }
}

document.addEventListener('DOMContentLoaded', function() {
    document.querySelectorAll('.thumb-button').forEach(function(btn) {
        btn.addEventListener('mouseenter', function() {
            if (this.querySelector('.thumb-preview')) return;
            var thumbImg = this.querySelector('img[data-large-src]');
            if (!thumbImg) return;
            var src = thumbImg.dataset.largeSrc || thumbImg.src;
            if (!src) return;
            var preview = document.createElement('img');
            preview.className = 'thumb-preview';
            preview.src = src;
            this.appendChild(preview);
        });
    });
});";
  }

  // Builds the per-type checkbox filter above a gallery. Reads window._tagState, so
  // tags.js must load before this one — the emit order preserves that.
  private static string GetTypeFilterScript()
  {
    return @"document.addEventListener('DOMContentLoaded', function() {
    var items = document.querySelectorAll('.gallery-item');
    var typeSet = new Set();
    items.forEach(function(el) {
        var tagsEl = el.querySelector('my-tags');
        if(!tagsEl) return;
        var firstTag = tagsEl.textContent.split(',')[0].trim();
        if(firstTag) typeSet.add(firstTag);
    });
    var container = document.getElementById('type-filter-checkboxes');
    if (!container) return;

    // All master checkbox — controls all type boxes but is not affected by them
    var allLabel = document.createElement('label');
    var allCb = document.createElement('input');
    allCb.type = 'checkbox';
    allCb.checked = true;
    allCb.addEventListener('change', function() {
        container.querySelectorAll('input[data-filter-type]').forEach(function(cb) {
            cb.checked = allCb.checked;
        });
        filterGallery();
    });
    allLabel.appendChild(allCb);
    allLabel.appendChild(document.createTextNode(' All'));
    container.appendChild(allLabel);

    Array.from(typeSet).sort().forEach(function(tag) {
        var label = document.createElement('label');
        var cb = document.createElement('input');
        cb.type = 'checkbox';
        cb.checked = true;
        cb.dataset.filterType = tag;
        cb.addEventListener('change', filterGallery);
        label.appendChild(cb);
        label.appendChild(document.createTextNode(' ' + tag));
        container.appendChild(label);
    });
    function filterGallery() {
        var hidden = new Set();
        container.querySelectorAll('input[data-filter-type]').forEach(function(cb) {
            if (!cb.checked) hidden.add(cb.dataset.filterType);
        });
        items.forEach(function(el) {
            var tagsEl = el.querySelector('my-tags');
            var firstType = tagsEl ? tagsEl.textContent.split(',')[0].trim() : '';
            el.style.display = (firstType && hidden.has(firstType)) ? 'none' : '';
        });
    }
    // Sync checkboxes with active tags from URL/anchor/cookie. A date filter (d:M/D/Y)
    // counts as filtered too, even though it puts no tag in activeTags — otherwise the
    // All box would stay checked over a filtered gallery.
    var tagState = window._tagState;
    var dateFiltered = !!(tagState && (tagState.datePatterns || []).length);
    if (tagState && !tagState.hasAll && (tagState.activeTags.size > 0 || dateFiltered)) {
        var typeCbs = Array.from(container.querySelectorAll('input[data-filter-type]'));
        var hasActiveTypeTag = typeCbs.some(function(cb) { return tagState.activeTags.has(cb.dataset.filterType.toLowerCase()); });
        if (hasActiveTypeTag) {
            allCb.checked = false;
            typeCbs.forEach(function(cb) {
                cb.checked = tagState.activeTags.has(cb.dataset.filterType.toLowerCase());
            });
            filterGallery();
        } else {
            // Non-type tags active (e.g. year) — uncheck All to signal filtered view, leave type boxes checked
            allCb.checked = false;
        }
    }
});";
  }

  // Writes every shared script file. Called from both GenerateAllPages and
  // GenerateStaticPages, because the footer references email.js on every page —
  // including the static-only ones.
  private async Task GenerateSharedScripts()
  {
    var files = new (string Name, string Body)[]
    {
      (TagsScriptFile,       GetTagsScript()),
      (EmailScriptFile,      GetEmailDecoderScript()),
      (KeysScriptFile,       GetKeyboardShortcutsScript()),
      (TypeFilterScriptFile, GetTypeFilterScript()),
      (ThumbsScriptFile,     GetThumbsScript()),
    };
    foreach (var (name, body) in files)
      await File.WriteAllTextAsync(Path.Combine(_outputDirectory, name), body);
    Console.WriteLine($"  ✓ shared scripts ({string.Join(", ", files.Select(f => f.Name))})");
  }
  // -----------------------------------------------------------------------

  public ArtworkHTML(string connectionString, string outputDirectory)
  {
    _connectionString = connectionString;
    _outputDirectory = outputDirectory;
  }

  private List<string> BuildErrorSummaryLines()
  {
    var lines = new List<string>
    {
      $"=== Artwork Page Errors | Generated {DateTime.Now:MMMM d, yyyy' at 'h:mm tt} | v{_version} ==="
    };
    foreach (var kvp in _errorCounts.OrderByDescending(x => x.Value))
      lines.Add($"  {kvp.Value,4}x  {kvp.Key}");
    lines.Add($"  {_polaroidCount,5}  Unmatched polaroids");
    lines.Add($"  {_scansCount,5}  Scans without art type");
    lines.Add($"  {_dateNotEnteredCount,5}  date not entered (year 1899)");
    lines.Add($"  {_dateUnknownCount,5}  date unknown (year 1900)");
    return lines;
  }

  private void CleanOutputDirectory()
  {
    foreach (var file in Directory.EnumerateFiles(_outputDirectory, "*.html", SearchOption.AllDirectories))
      File.Delete(file);
    foreach (var file in Directory.EnumerateFiles(_outputDirectory, "*.css", SearchOption.AllDirectories))
      File.Delete(file);
    foreach (var file in Directory.EnumerateFiles(_outputDirectory, "*.js", SearchOption.AllDirectories))
      File.Delete(file);
  }

  private async Task GenerateLightboxScript()
  {
    await File.WriteAllTextAsync(Path.Combine(_outputDirectory, "lightbox.js"), GetLightboxScript());
  }

  private static string GetLightboxScriptTag(string pathPrefix = "")
  {
    return $"<script src='{pathPrefix}lightbox.js'></script>";
  }

  public async Task GenerateStaticPages()
  {
    CleanOutputDirectory();
    await GenerateIndexPage();
    await GenerateAdminPage();
    await GenerateCopyrightPage();
    await GenerateHowIsMadePage();
    await GenerateCreditsPage();
    await GenerateHelpPage(null);
    await GenerateFeedbackPage();
    await GenerateOpensourcePage();
    await GenerateStylesheet();
    await GenerateLightboxScript();
    await GenerateSharedScripts();

    Console.WriteLine("  ✓ index.html - Landing page");
    Console.WriteLine("  ✓ admin.html - Admin page (password-gated)");
    Console.WriteLine("  ✓ copyright.html");
    Console.WriteLine("  ✓ howisitmade.html");
    Console.WriteLine("  ✓ credits.html");
    Console.WriteLine("  ✓ help.html");
    Console.WriteLine("  ✓ feedback.html");
    Console.WriteLine("  ✓ opensource.html");
    Console.WriteLine("  ✓ style.css - Stylesheet");
    Console.WriteLine("  ✓ lightbox.js - Lightbox script");
  }

  public async Task GenerateAllPages()
  {
    CleanOutputDirectory();
    await GenerateIndexPage();
    await GenerateStatisticsPage();
    await GenerateArtworkPages();
    await GenerateShowsPage();
    await GeneratePhotoPages();
    await GenerateArchivePages();
    // Generated after the data pages so the error summary below the admin buttons
    // reflects this run's actual counts (populated during GenerateArtworkPages).
    await GenerateAdminPage(BuildErrorSummaryLines());
    await GenerateCopyrightPage();
    await GenerateHowIsMadePage();
    await GenerateCreditsPage();

    var years = new List<int>();
    var yearSql = "SELECT DISTINCT EXTRACT(YEAR FROM create_dt)::int FROM artwork WHERE create_dt IS NOT NULL AND EXTRACT(YEAR FROM create_dt) != 1900 ORDER BY 1";
    await using (var conn = new NpgsqlConnection(_connectionString))
    {
      await conn.OpenAsync();
      await using var cmd = new NpgsqlCommand(yearSql, conn);
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync())
        years.Add(reader.GetInt32(0));
    }

    var sketchPages = new Dictionary<int, List<int>>();
    var sketchPageSql = "SELECT DISTINCT sketchbook_number, page_number FROM sketch WHERE (hide IS NOT TRUE) AND sketchbook_number IS NOT NULL AND page_number IS NOT NULL ORDER BY sketchbook_number, page_number";
    await using (var conn2 = new NpgsqlConnection(_connectionString))
    {
      await conn2.OpenAsync();
      await using var cmd2 = new NpgsqlCommand(sketchPageSql, conn2);
      await using var reader2 = await cmd2.ExecuteReaderAsync();
      while (await reader2.ReadAsync())
      {
        int bookNum = reader2.GetInt32(0);
        int pageNum = reader2.GetInt32(1);
        if (!sketchPages.ContainsKey(bookNum))
          sketchPages[bookNum] = new List<int>();
        sketchPages[bookNum].Add(pageNum);
      }
    }
    await GenerateHelpPage(years, sketchPages);
    await GenerateFeedbackPage();
    await GenerateOpensourcePage();
    await GenerateStylesheet();
    await GenerateLightboxScript();
    await GenerateSharedScripts();
    await GenerateSitemapAndRobots();

    Console.WriteLine("  ✓ index.html - Landing page");
    Console.WriteLine("  ✓ admin.html - Admin page (password-gated)");
    Console.WriteLine("  ✓ statistics.html - Archive statistics");
    Console.WriteLine("  ✓ artwork.html - Complete artwork list");
    Console.WriteLine("  ✓ scans.html - Scan files not in database");
    Console.WriteLine("  ✓ copyright.html");
    Console.WriteLine("  ✓ howisitmade.html");
    Console.WriteLine("  ✓ credits.html");
    Console.WriteLine("  ✓ help.html");
    Console.WriteLine("  ✓ feedback.html");
    Console.WriteLine("  ✓ opensource.html");
    Console.WriteLine("  ✓ style.css - Stylesheet");
    Console.WriteLine("  ✓ lightbox.js - Lightbox script");

    Console.WriteLine();
    foreach (var line in BuildErrorSummaryLines())
      Console.WriteLine(line);

    if (_shortDescriptions.Count > 0)
    {
      Console.WriteLine();
      Console.WriteLine($"  ! {_shortDescriptions.Count} indexable page(s) have a meta description under {MetaDescMin} chars (Bing flags these):");
      foreach (var p in _shortDescriptions.Distinct())
        Console.WriteLine($"      {p}");
    }
  }


  private static string BlankOrComment(string inS, string prepend = "")
  {
    if (!string.IsNullOrEmpty(inS))
    {
      return ("<!--" + prepend + inS + "-->");
    }
    else
      return ("");
  }

  private static string DateOrEmpty(DateTime dt) =>
    (dt == DateTime.MinValue || dt.Year == 1900) ? "" : dt.ToShortDateString();

  // Machine-readable date for a gallery item, so tags.js can match the d:M/D/Y filter
  // (see GetTagsScript). ISO order keeps it unambiguous and locale-independent — the
  // displayed date uses ToShortDateString, which is not safe to parse. Omitted for the
  // placeholder years, since 1899 = "not yet entered" and 1900 = "unknown" are not
  // real dates and must not match a date filter.
  private static string DateAttr(DateTime dt) =>
    (dt == DateTime.MinValue || dt.Year == 1899 || dt.Year == 1900)
      ? "" : $" data-date='{dt:yyyy-MM-dd}'";

  private static string BlankOrWithBR(string inS, string prepend = "")
  {
    if (!string.IsNullOrEmpty(inS))
    {
      return (prepend + inS + "<br/>");
    }
    else
      return ("");
  }

  private static string BlankOrWithBR(string inS, string prepend = "", string append = "")
  {
    if (!string.IsNullOrEmpty(inS))
    {
      return (prepend + inS + append + "<br/>");
    }
    else
      return ("");
  }

  // Builds the page <head> + opening banner.
  //   canonicalPath : root-relative path of THIS page ("" = home). null = no canonical
  //                   and the page is left out of the sitemap.
  //   description   : page-specific meta description (falls back to the site default).
  //   ogImage       : absolute image URL for social cards (falls back to the site default).
  //   ogType        : "website" (default) or "article" for detail pages.
  //   noindex       : true for dev/admin/hidden pages -> robots noindex,nofollow and
  //                   excluded from the sitemap.
  private string GetHtmlHeader(string title, string pathPrefix = "",
      string? canonicalPath = null, string? description = null,
      string? ogImage = null, string ogType = "website", bool noindex = false)
  {
    var desc = FitDescription(string.IsNullOrWhiteSpace(description) ? SiteDefaultDescription : description!);
    if (!noindex && canonicalPath != null && desc.Length < MetaDescMin)
      _shortDescriptions.Add($"{(canonicalPath == "" ? "index.html" : canonicalPath)} ({desc.Length} chars)");
    var img = string.IsNullOrWhiteSpace(ogImage) ? SiteDefaultOgImage : ogImage!;
    var robots = noindex ? "noindex, nofollow" : "index, follow";

    string canonical = "", ogUrl = "";
    if (canonicalPath != null)
    {
      var abs = SiteBaseUrl + canonicalPath;
      canonical = $"\n    <link rel='canonical' href='{EscapeAttr(abs)}'>";
      ogUrl = $"\n    <meta property='og:url' content='{EscapeAttr(abs)}'>";
      if (!noindex && !_sitemapPaths.Contains(canonicalPath))
        _sitemapPaths.Add(canonicalPath);
    }

    var d = EscapeAttr(desc);
    var t = EscapeAttr(title);
    return $@"<!DOCTYPE html>
<html lang='en'>
<head>
    <meta charset='UTF-8'>
    <meta name='viewport' content='width=device-width, initial-scale=1.0'>
    <title>{EscapeHtml(title)}</title>
    <meta name='description' content='{d}'>
    <meta name='author' content='{SiteAuthor}'>
    <meta name='robots' content='{robots}'>{canonical}
    <meta property='og:site_name' content='{SiteName}'>
    <meta property='og:type' content='{EscapeAttr(ogType)}'>
    <meta property='og:title' content='{t}'>
    <meta property='og:description' content='{d}'>{ogUrl}
    <meta property='og:image' content='{EscapeAttr(img)}'>
    <meta property='og:locale' content='en_US'>
    <meta name='twitter:card' content='summary_large_image'>
    <meta name='twitter:title' content='{t}'>
    <meta name='twitter:description' content='{d}'>
    <meta name='twitter:image' content='{EscapeAttr(img)}'>
    <link rel='icon' type='image/png' href='/favicon.png'>
    <link rel='stylesheet' href='{pathPrefix}style.css'>
</head>
<body>
<div class='site-notice'>
    <strong>Now in alpha testing</strong> &mdash; everyone is asked to send bugs and comments to {ObfuscatedEmailLink("keithlongarchive@gmail.com", "our email address (enable JavaScript)")}.
</div>
  ";
  }

  // Writes robots.txt + sitemap.xml. robots.txt allows all crawling and points at
  // the sitemap; dev/admin/hidden pages stay out of the index via their per-page
  // noindex meta (so crawlers can still read that directive) and are simply not
  // listed in the sitemap. Call AFTER all pages are generated so _sitemapPaths is
  // fully populated.
  private async Task GenerateSitemapAndRobots()
  {
    var robots = "User-agent: *\nAllow: /\n\nSitemap: " + SiteBaseUrl + "sitemap.xml\n";
    await File.WriteAllTextAsync(Path.Combine(_outputDirectory, "robots.txt"), robots);

    // <lastmod> is per-page and only moves when that page's content actually changed.
    // Stamping every URL with today's date on every generate tells search engines all
    // 243 pages changed at once, which is false — and Google responds by ignoring the
    // field entirely. So we hash each generated page and reuse the previously recorded
    // date whenever the hash is unchanged (see PageContentHash / sitemap-state.json).
    var previous = LoadSitemapState();
    var current = new Dictionary<string, SitemapEntryState>(StringComparer.Ordinal);
    var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
    int changed = 0, carried = 0;

    var sb = new StringBuilder();
    sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
    sb.AppendLine("<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">");
    foreach (var path in _sitemapPaths.Distinct().OrderBy(p => p, StringComparer.Ordinal))
    {
      var hash = PageContentHash(path);
      var lastmod = today;
      if (hash != null
          && previous.TryGetValue(path, out var prev)
          && prev.Hash == hash
          && !string.IsNullOrEmpty(prev.LastMod))
      {
        lastmod = prev.LastMod;   // unchanged since that date — keep it
        carried++;
      }
      else
      {
        changed++;
      }
      if (hash != null)
        current[path] = new SitemapEntryState { Hash = hash, LastMod = lastmod };

      var loc = (SiteBaseUrl + path).Replace("&", "&amp;");
      sb.AppendLine("  <url>");
      sb.AppendLine($"    <loc>{loc}</loc>");
      sb.AppendLine($"    <lastmod>{lastmod}</lastmod>");
      sb.AppendLine("  </url>");
    }
    sb.AppendLine("</urlset>");
    await File.WriteAllTextAsync(Path.Combine(_outputDirectory, "sitemap.xml"), sb.ToString());
    await SaveSitemapState(current);
    Console.WriteLine($"  ✓ robots.txt + sitemap.xml ({_sitemapPaths.Distinct().Count()} URLs; "
                      + $"{changed} dated today, {carried} unchanged)");
  }

  // Recorded state for one sitemap URL: the hash of the page as last generated, and the
  // date that version first appeared (its <lastmod>).
  private sealed class SitemapEntryState
  {
    public string Hash { get; set; } = "";
    public string LastMod { get; set; } = "";
  }

  // Where the per-page lastmod state is kept. Deliberately OUTSIDE the output directory:
  // the deploy step runs `aws s3 sync artwork_html/`, which would otherwise publish it.
  private string SitemapStatePath =>
    Path.Combine(Directory.GetParent(_outputDirectory)?.FullName ?? _outputDirectory,
                 "sitemap-state.json");

  // Every footer carries "Generated <date> at <time> | v<version>", so a page's bytes
  // differ on every run even when nothing about its content changed. Strip that line
  // before hashing, or nothing would ever compare equal.
  private static readonly Regex FooterStampRegex =
    new(@"<p>Keith Long Archive \| Generated .*?</p>", RegexOptions.Compiled);

  // SHA-256 of a generated page, ignoring the footer's generation stamp.
  // Returns null if the file isn't there (then the URL just gets today's date).
  private string? PageContentHash(string sitemapPath)
  {
    var relative = sitemapPath.Length == 0 ? "index.html" : sitemapPath;
    var file = Path.Combine(_outputDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
    if (!File.Exists(file)) return null;
    try
    {
      var text = FooterStampRegex.Replace(File.ReadAllText(file), "");
      return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
    catch (IOException)
    {
      return null;
    }
  }

  private Dictionary<string, SitemapEntryState> LoadSitemapState()
  {
    try
    {
      if (!File.Exists(SitemapStatePath))
        return new Dictionary<string, SitemapEntryState>(StringComparer.Ordinal);
      var parsed = JsonSerializer.Deserialize<Dictionary<string, SitemapEntryState>>(
        File.ReadAllText(SitemapStatePath));
      return parsed == null
        ? new Dictionary<string, SitemapEntryState>(StringComparer.Ordinal)
        : new Dictionary<string, SitemapEntryState>(parsed, StringComparer.Ordinal);
    }
    catch (Exception ex)
    {
      // Losing the state file is harmless: every URL just gets today's date again.
      Console.WriteLine($"  ! Couldn't read sitemap-state.json ({ex.Message}); "
                        + "all lastmod dates set to today.");
      return new Dictionary<string, SitemapEntryState>(StringComparer.Ordinal);
    }
  }

  private async Task SaveSitemapState(Dictionary<string, SitemapEntryState> state)
  {
    try
    {
      var json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
      await File.WriteAllTextAsync(SitemapStatePath, json);
    }
    catch (Exception ex)
    {
      Console.WriteLine($"  ! Couldn't write sitemap-state.json ({ex.Message}); "
                        + "next run will re-date every URL.");
    }
  }

  private string GetHtmlFooter(string pathPrefix = "")
  {
    return $@"
    <footer>
        <nav class='footer-nav'>
            <a href='{pathPrefix}copyright.html'>Copyright (can I copy?) details</a>
            <a href='{pathPrefix}howisitmade.html'>How it is made</a>
            <a href='{pathPrefix}credits.html'>Credits &amp; thanks</a>
            <a href='{pathPrefix}help.html'>Help</a>
            <a href='{pathPrefix}feedback.html'>Feedback</a>
            <a href='{pathPrefix}opensource.html'>Opensource</a>
        </nav>
        <p>Keith Long Archive | Generated {DateTime.Now:MMMM d, yyyy' at 'h:mm tt} | v{_version}</p>
    </footer>
    {SharedScriptTag(EmailScriptFile, pathPrefix)}
</body>
</html>";
  }

  private string EscapeHtml(string? text)
  {
    if (string.IsNullOrEmpty(text)) return "";
    return text.Replace("&", "&amp;")
               .Replace("<", "&lt;")
               .Replace(">", "&gt;")
               .Replace("\"", "&quot;")
               .Replace("'", "&#39;");
  }

  private static string GetLightboxHtml()
  {
    return @"<div id='lightbox' class='lightbox'>
  <div class='lightbox-overlay'></div>
  <div class='lightbox-container'>
    <button class='lightbox-prev' title='Previous artwork (&#8592;)'>&#10094;</button>
    <div class='lightbox-content'>
      <button class='lightbox-close' title='Close (Esc)'>&#x2715;</button>
      <img class='lightbox-img' src='' alt='' />
      <div class='lightbox-view-nav' style='display:none'>
        <button class='lightbox-view-prev' title='Previous view (&#8593;)'>&#10094;</button>
        <span class='lightbox-view-label'></span>
        <button class='lightbox-view-next' title='Next view (&#8595;)'>&#10095;</button>
      </div>
      <div class='lightbox-caption'></div>
    </div>
    <button class='lightbox-next' title='Next artwork (&#8594;)'>&#10095;</button>
  </div>
</div>";
  }

  private static string GetLightboxScript()
  {
    return @"(function() {
  var lb = document.getElementById('lightbox');
  var lbImg = lb.querySelector('.lightbox-img');
  var lbCaption = lb.querySelector('.lightbox-caption');
  var lbPrev = lb.querySelector('.lightbox-prev');
  var lbNext = lb.querySelector('.lightbox-next');
  var lbClose = lb.querySelector('.lightbox-close');
  var lbViewNav = lb.querySelector('.lightbox-view-nav');
  var lbViewPrev = lb.querySelector('.lightbox-view-prev');
  var lbViewNext = lb.querySelector('.lightbox-view-next');
  var lbViewLabel = lb.querySelector('.lightbox-view-label');
  var items = [], currentIndex = 0;
  var currentViews = [], currentView = 0;

  function getItemViews(item) {
    var views = [];
    var mainAnchor = item.querySelector(':scope > a');
    if (mainAnchor && mainAnchor.href) {
      views.push({ src: mainAnchor.href, label: 'Main' });
    }
    item.querySelectorAll('.thumb-button').forEach(function(btn) {
      if (btn.href) {
        views.push({ src: btn.href, label: btn.title || 'View' });
      }
    });
    return views;
  }

  function openLightbox(item, viewHref) {
    items = Array.from(document.querySelectorAll('.gallery-item.tag-active'));
    currentIndex = items.indexOf(item);
    showItem(currentIndex);
    if (viewHref) {
      var i = currentViews.findIndex(function(v) { return v.src === viewHref; });
      if (i > 0) showView(i);
    }
    lb.classList.add('active');
    document.body.style.overflow = 'hidden';
  }
  function closeLightbox() {
    lb.classList.remove('active');
    document.body.style.overflow = '';
  }
  function showView(viewIndex) {
    currentView = viewIndex;
    lbImg.src = currentViews[currentView].src;
    lbViewLabel.textContent = currentViews[currentView].label + ' (' + (currentView + 1) + '/' + currentViews.length + ')';
    lbViewPrev.style.visibility = currentView > 0 ? '' : 'hidden';
    lbViewNext.style.visibility = currentView < currentViews.length - 1 ? '' : 'hidden';
  }
  function showItem(index) {
    var item = items[index];
    currentViews = getItemViews(item);
    currentView = 0;
    lbImg.src = currentViews.length > 0 ? currentViews[0].src : '';
    if (currentViews.length > 1) {
      lbViewNav.style.display = '';
      lbViewLabel.textContent = currentViews[0].label + ' (1/' + currentViews.length + ')';
      lbViewPrev.style.visibility = 'hidden';
      lbViewNext.style.visibility = '';
    } else {
      lbViewNav.style.display = 'none';
    }
    var descEl = item.querySelector('.item-description');
    lbCaption.innerHTML = descEl ? descEl.innerHTML : '';
    lbPrev.style.visibility = index > 0 ? '' : 'hidden';
    lbNext.style.visibility = index < items.length - 1 ? '' : 'hidden';
  }
  function navigateArtwork(dir) {
    var next = currentIndex + dir;
    if (next >= 0 && next < items.length) { currentIndex = next; showItem(currentIndex); }
  }
  function navigateView(dir) {
    var next = currentView + dir;
    if (next >= 0 && next < currentViews.length) { showView(next); }
  }

  document.addEventListener('click', function(e) {
    if (e.ctrlKey || e.metaKey || e.shiftKey || e.button !== 0) return;
    var thumbAnchor = e.target.closest('.thumb-button');
    if (thumbAnchor) {
      var galleryItem = thumbAnchor.closest('.gallery-item');
      if (galleryItem) {
        e.preventDefault();
        openLightbox(galleryItem, thumbAnchor.href);
        return;
      }
    }
    var anchor = e.target.closest('.gallery-item > a');
    if (!anchor) return;
    e.preventDefault();
    openLightbox(anchor.closest('.gallery-item'));
  });
  lbPrev.addEventListener('click', function() { navigateArtwork(-1); });
  lbNext.addEventListener('click', function() { navigateArtwork(1); });
  lbViewPrev.addEventListener('click', function() { navigateView(-1); });
  lbViewNext.addEventListener('click', function() { navigateView(1); });
  lbClose.addEventListener('click', closeLightbox);
  lb.querySelector('.lightbox-overlay').addEventListener('click', closeLightbox);
  document.addEventListener('keydown', function(e) {
    if (!lb.classList.contains('active')) return;
    if (e.key === 'ArrowLeft') navigateArtwork(-1);
    if (e.key === 'ArrowRight') navigateArtwork(1);
    if (e.key === 'ArrowUp') { e.preventDefault(); navigateView(-1); }
    if (e.key === 'ArrowDown') { e.preventDefault(); navigateView(1); }
    if (e.key === 'Escape') closeLightbox();
  });
})();";
  }
}
