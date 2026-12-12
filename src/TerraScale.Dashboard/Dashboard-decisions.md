# Dashboard design decisions

## Product language

Describe TerraScale as a managed document database. Name the three collection modes Schema, Schemaless and Hybrid. Explain relationships with linked documents, references and includes. Keep public pages, metadata, examples, the demo and dashboard focused on the document API. Omit the underlying storage engine and its query language.

## Layout and navigation

The dashboard always uses dark mode, regardless of saved preferences or the operating system. Keep the existing dark surfaces, brand blue and typography. Use compact tables, rows and tabs. Reserve panels for content that needs a boundary. Start pages with useful controls or data. Omit repeated page titles, category labels and introductory paragraphs. Keep accessible page names, field guidance and warnings.

Keep New and the profile avatar together on the right of the app bar at every width. The profile popover holds account details, plan, region health, support and sign-out. Keep the bottom of the sidebar clear. Use aligned gutters for toolbars and content, and use dividers between table rows.

Center the TerraScale wordmark within the navigation header and console search on the viewport. Keep project selection available only in the app bar, including at narrow widths. Omit the live status pill and theme picker. Preserve real-time updates. Project changes must update the active context and clear resource selections that belong to the old project.

- Projects uses the full directory layout (option A). Show owned and shared projects together with IDs, roles, creation dates and actions. Use one searchable project menu in the top bar. It lists all owned and shared projects, marks the current one and links to the directory and creation dialog. Keep creation and renaming in dialogs. Group project shortcuts in each row menu without a duplicate action strip below the table.
- Connect contains the selected project’s SDK setup and MCP configuration.
- Databases owns schema work, backups and Document Explorer. Open the explorer from database details, preserve database and collection context and provide a way back. Keep existing deep links working.
- Auth groups members, invitations, API keys, OAuth applications, feature gates and audit history. Link each section directly and retain the active project.

## Color rules for all TerraScale surfaces

Reserve yellow and its variants, including gold and amber, for warnings. Reserve red and its variants, including coral, rose and pink, for errors. Avoid orange and other warm substitutes for these colors. Apply this rule to light and dark surfaces, navigation, icons, avatars, project identities, charts, status badges, menus, documentation and marketing. Preserve the official colors of country flags and third-party trademarks.

Use saturated blue, indigo, violet, cyan, teal and emerald for identity. Keep each project’s color stable across pages. Use neutral colors for ordinary actions including delete and sign-out. Give irreversible actions a separate confirmation with an explicit warning. Include words or icons to convey state independently of color.

## Interactions

Use a custom searchable project picker. Retain native select behavior in forms with themed dropdowns and a dark fallback. Include the relevant project or account identity in action menus. Support keyboard navigation, visible focus, Escape and outside-click dismissal.

Use dialogs for create and edit forms across the console. API key creation pairs a permission preset with independent scope switches. Keep the selected preset in sync, show the one-time visibility notice and offer Cancel alongside Create API key. Keep filters and search in the page. Quick actions and the command palette open the same dialogs. Make dialogs keyboard accessible, preserve inputs during live refresh and keep consequential confirmations separate.

On first use, show the current account and plan, link back from account review and billing, then guide the user through the first project and database. Returning users with projects go straight to the directory.

Database placement supports one or more discovered regions. Make map pins and their labels the selection controls, including for keyboard users. Show a count and selected locations, prevent deselecting the last region and offer buttons for regions without coordinates. Preserve the animated connections, selection ripples and creation feedback from the previous dashboard. Respect reduced motion.

Always show compact flag, region code and latency labels on the map. Show flags alongside region names throughout the dashboard. Use a globe for unknown locations. Measure the approximate HTTP round trip from the browser and refresh while visible. Use the regional health endpoint without credentials. Do not request location access. Use a dash for unavailable measurements.

Keep the previous view visible during navigation with a thin progress bar. On a cold load use a short, delayed status indicator. Avoid flashing placeholder cards.

## Review before release

Check the new-account path, project switching, deep links, dialog cancellation and creation in multiple regions. Review desktop and narrow layouts with sample data. Review the full dashboard preview before deployment.
