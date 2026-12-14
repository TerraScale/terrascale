namespace TerraScale.Dashboard.Pages.Databases.Models;

public static class DirectoryLocale
{
    public const string Apply =
        "const count = new Intl.NumberFormat(undefined, {notation: 'compact', maximumFractionDigits: 1}); "
        + "const date = new Intl.DateTimeFormat(undefined, {dateStyle: 'medium'}); "
        + "el.querySelectorAll('[data-locale-count]').forEach(n => { const v = Number(n.dataset.localeCount); if (Number.isFinite(v)) n.textContent = count.format(v); }); "
        + "el.querySelectorAll('time[data-locale-date]').forEach(n => { const d = new Date(n.dateTime); if (!Number.isNaN(d.getTime())) n.textContent = date.format(d); })";
}
