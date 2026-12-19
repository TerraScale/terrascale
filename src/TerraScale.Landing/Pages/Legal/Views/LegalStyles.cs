using Microsoft.AspNetCore.Components;

namespace TerraScale.Landing.Pages.Legal.Views;

internal static class LegalStyles
{
    public static readonly MarkupString Markup = new("""
        <style>
        .legal-page .ts-site-header-actions {
          display: flex;
          align-items: center;
          gap: 10px;
          flex-shrink: 0;
        }
        .legal-page .ts-site-nav-link {
          display: inline-flex;
          align-items: center;
          min-height: 36px;
          padding: 0 10px;
          border-radius: var(--ts-r-md);
          color: var(--ts-muted);
          font-size: var(--ts-t-ui);
          font-weight: var(--ts-w-medium);
          text-decoration: none;
          white-space: nowrap;
        }
        .legal-page .ts-site-nav-link:hover,
        .legal-page .ts-site-nav-link.is-active {
          color: var(--ts-ink);
          background: var(--ts-hover);
        }
        .legal-page .ts-site-menu-toggle {
          display: none;
        }
        @media (min-width: 960px) {
          .legal-page .ts-site-mobile-nav {
            display: none !important;
          }
        }
        .legal-page .ts-site-footer-grid {
          grid-template-columns: minmax(220px, 1.7fr) repeat(4, minmax(110px, 1fr));
          gap: var(--ts-s-6);
        }
        .legal-page .ts-site-footer-brand {
          display: flex;
          flex-direction: column;
          align-items: flex-start;
          gap: 12px;
        }
        .legal-page .ts-site-footer-summary {
          margin: 0;
          color: var(--ts-muted);
          font-size: var(--ts-t-ui);
          line-height: 1.55;
          max-width: 32ch;
        }
        .legal-page .ts-site-footer a[aria-current="page"] {
          color: var(--ts-ink);
          font-weight: var(--ts-w-medium);
        }
        .ts-legal-main {
          padding: clamp(32px, 4vw, 56px) 0 clamp(56px, 6vw, 88px);
          background: var(--ts-bg);
          scroll-margin-top: 76px;
        }
        .ts-legal-grid {
          display: grid;
          grid-template-columns: 248px minmax(0, 1fr);
          gap: clamp(32px, 4.5vw, 72px);
          align-items: start;
        }
        .ts-legal-rail {
          grid-column: 1;
          position: sticky;
          top: 92px;
          display: flex;
          flex-direction: column;
          gap: 24px;
          max-height: calc(100svh - 112px);
          overflow-y: auto;
          padding-right: 4px;
        }
        .ts-legal-column {
          grid-column: 2;
          min-width: 0;
        }
        .ts-legal-rail-group {
          display: flex;
          flex-direction: column;
          gap: 8px;
        }
        .ts-legal-rail-label {
          margin: 0;
          padding-left: 10px;
          color: var(--ts-muted);
          font-size: var(--ts-t-label);
          font-weight: var(--ts-w-medium);
          line-height: 1.4;
        }
        .ts-legal-doc-nav,
        .ts-legal-toc {
          display: flex;
          flex-direction: column;
          gap: 2px;
        }
        .ts-legal-doc-link {
          display: flex;
          align-items: center;
          gap: 10px;
          min-height: 38px;
          padding: 6px 10px;
          border-radius: var(--ts-r-md);
          color: var(--ts-muted);
          font-size: var(--ts-t-ui);
          font-weight: var(--ts-w-medium);
          text-decoration: none;
          transition: color var(--ts-m-in) var(--ts-ease), background-color var(--ts-m-in) var(--ts-ease);
        }
        .ts-legal-doc-link:hover {
          background: var(--ts-hover);
          color: var(--ts-ink);
        }
        .ts-legal-doc-link.is-active {
          background: var(--ts-selected);
          color: var(--ts-ink);
          box-shadow: inset 2px 0 0 var(--ts-accent);
        }
        .ts-legal-toc {
          border-left: 1px solid var(--ts-line);
          padding-left: 8px;
          margin-left: 10px;
        }
        .ts-legal-toc-link {
          display: flex;
          align-items: baseline;
          gap: 8px;
          padding: 6px 8px;
          border-radius: var(--ts-r-sm);
          color: var(--ts-muted);
          font-size: var(--ts-t-label);
          line-height: 1.4;
          text-decoration: none;
          transition: color var(--ts-m-in) var(--ts-ease), background-color var(--ts-m-in) var(--ts-ease);
        }
        .ts-legal-toc-link[aria-current],
        .ts-legal-toc-mobile-link[aria-current] {
          background: var(--ts-selected);
          box-shadow: inset 2px 0 0 var(--ts-accent);
          color: var(--ts-ink);
        }
        .ts-legal-toc-link:hover {
          background: var(--ts-hover);
          color: var(--ts-ink);
        }
        .ts-legal-toc-num {
          color: var(--ts-subtle);
          flex-shrink: 0;
          min-width: 1.6em;
        }
        .ts-legal-rail-actions {
          position: sticky;
          bottom: 0;
          background: var(--ts-bg);
          padding-top: 8px;
          border-top: 1px solid var(--ts-line);
        }
        .ts-legal-print-mobile {
          display: none;
          align-self: flex-start;
        }
        .ts-legal-top {
          display: inline-flex;
          align-items: center;
          align-self: flex-start;
          min-height: 44px;
          color: var(--ts-link);
        }
        .ts-legal-print-btn {
          min-height: 44px;
          width: 100%;
          justify-content: center;
        }
        .ts-legal-column {
          min-width: 0;
          max-width: 96ch;
          display: flex;
          flex-direction: column;
          gap: 28px;
        }
        .ts-legal-mobile-tabs {
          display: none;
          flex-wrap: wrap;
          gap: 8px;
          padding-bottom: 16px;
          border-bottom: 1px solid var(--ts-line);
        }
        .ts-legal-mobile-tab {
          display: inline-flex;
          align-items: center;
          min-height: 44px;
          padding: 0 14px;
          border: 1px solid var(--ts-line);
          border-radius: var(--ts-r-md);
          background: var(--ts-surface);
          color: var(--ts-muted);
          font-size: var(--ts-t-ui);
          font-weight: var(--ts-w-medium);
          text-decoration: none;
        }
        .ts-legal-mobile-tab.is-active {
          border-color: var(--ts-accent);
          background: var(--ts-accent-soft);
          color: var(--ts-ink);
        }
        .ts-legal-header {
          margin: 0;
          display: flex;
          flex-direction: column;
          gap: 14px;
          padding-bottom: 24px;
          border-bottom: 1px solid var(--ts-line);
        }
        .ts-legal-meta-bar {
          display: flex;
          flex-wrap: wrap;
          align-items: center;
          gap: 8px 10px;
          font-size: var(--ts-t-label);
          color: var(--ts-muted);
        }
        .ts-legal-date-badge {
          display: inline-flex;
          align-items: center;
          gap: 4px;
          min-height: 28px;
          padding: 4px 10px;
          border: 1px solid var(--ts-line);
          border-radius: var(--ts-r-pill);
          background: var(--ts-surface);
          color: var(--ts-ink-body);
          font-weight: var(--ts-w-medium);
          line-height: 1.2;
        }
        .ts-legal-date-sep {
          color: var(--ts-subtle);
        }
        .ts-legal-date-meta {
          color: var(--ts-muted);
        }
        .ts-legal-title {
          margin: 0;
          color: var(--ts-ink);
          font-size: clamp(2rem, 2vw + 1.25rem, 2.875rem);
          font-weight: var(--ts-w-medium);
          line-height: 1.12;
          letter-spacing: -0.028em;
          text-wrap: balance;
        }
        .ts-legal-lead {
          margin: 0;
          color: var(--ts-muted);
          font-size: clamp(1rem, 0.25vw + 0.95rem, 1.125rem);
          line-height: 1.6;
        }
        .ts-legal-summary {
          display: flex;
          flex-direction: column;
          gap: 14px;
          margin: 0;
          border: 0;
          padding: 0;
          background: transparent;
        }
        .ts-legal-summary-title {
          margin: 0;
          color: var(--ts-ink);
          font-size: var(--ts-t-ui);
          font-weight: var(--ts-w-medium);
          letter-spacing: -0.01em;
        }
        .ts-legal-summary-grid {
          display: grid;
          grid-template-columns: repeat(2, minmax(0, 1fr));
          gap: 14px 24px;
          margin: 0;
        }
        .ts-legal-summary-item {
          display: flex;
          flex-direction: column;
          gap: 3px;
          min-width: 0;
        }
        .ts-legal-summary-item dt {
          color: var(--ts-muted);
          font-size: var(--ts-t-label);
          font-weight: var(--ts-w-medium);
        }
        .ts-legal-summary-item dd {
          margin: 0;
          color: var(--ts-ink);
          font-size: 0.9375rem;
          line-height: 1.45;
          overflow-wrap: anywhere;
        }
        .ts-legal-toc-mobile {
          display: none;
          margin: 0;
          border: 1px solid var(--ts-line);
          border-radius: var(--ts-r-lg);
          background: var(--ts-surface);
        }
        .ts-legal-toc-mobile-trigger {
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 12px;
          min-height: 44px;
          padding: 10px 16px;
          color: var(--ts-ink);
          font-size: var(--ts-t-ui);
          font-weight: var(--ts-w-medium);
          cursor: pointer;
          list-style: none;
        }
        .ts-legal-toc-mobile-trigger::-webkit-details-marker {
          display: none;
        }
        .ts-legal-toc-mobile[open] .ts-legal-toc-mobile-trigger svg {
          transform: rotate(180deg);
        }
        .ts-legal-toc-mobile-list {
          display: flex;
          flex-direction: column;
          border-top: 1px solid var(--ts-line);
          padding: 8px;
        }
        .ts-legal-toc-mobile-link {
          display: flex;
          align-items: center;
          gap: 8px;
          min-height: 44px;
          padding: 6px 10px;
          border-radius: var(--ts-r-sm);
          color: var(--ts-ink-body);
          font-size: var(--ts-t-ui);
          text-decoration: none;
        }
        .ts-legal-toc-mobile-link:hover {
          background: var(--ts-hover);
          color: var(--ts-ink);
        }
        .ts-legal-prose {
          display: flex;
          flex-direction: column;
          gap: 18px;
          color: var(--ts-ink-body);
          font-size: 1rem;
          line-height: 1.68;
        }
        .ts-legal-prose p {
          margin: 0;
          overflow-wrap: anywhere;
        }
        .ts-legal-prose strong {
          color: var(--ts-ink);
          font-weight: var(--ts-w-medium);
        }
        .ts-legal-prose code {
          font-size: 0.875em;
        }
        .ts-legal-prose :where(a:not(.ts-btn):not(.ts-legal-anchor)) {
          color: var(--ts-link);
          text-decoration: underline;
          text-decoration-color: color-mix(in oklab, var(--ts-link) 45%, transparent);
          text-underline-offset: 3px;
        }
        .ts-legal-prose :where(a:not(.ts-btn):not(.ts-legal-anchor)):hover {
          color: var(--ts-ink);
          text-decoration-color: var(--ts-ink);
        }
        .ts-legal-prose ul,
        .ts-legal-prose ol {
          display: flex;
          flex-direction: column;
          gap: 10px;
          margin: 0;
          padding-left: 22px;
        }
        .ts-legal-prose li {
          padding-left: 2px;
        }
        .ts-legal-section {
          display: flex;
          flex-direction: column;
          gap: 14px;
          margin-top: 12px;
          padding-top: 24px;
          border-top: 1px solid var(--ts-line);
        }
        .ts-legal-section-body {
          display: flex;
          flex-direction: column;
          gap: 14px;
        }
        .ts-legal-heading {
          display: flex;
          align-items: baseline;
          gap: 8px;
          margin: 0;
          color: var(--ts-ink);
          font-size: clamp(1.3125rem, 0.7vw + 1.1rem, 1.5625rem);
          font-weight: var(--ts-w-medium);
          line-height: 1.25;
          letter-spacing: -0.02em;
          scroll-margin-top: 92px;
        }
        .ts-legal-heading-num {
          color: var(--ts-muted);
          font-weight: var(--ts-w-body);
        }
        .ts-legal-anchor {
          margin-left: 2px;
          padding: 0 4px;
          border-radius: var(--ts-r-sm);
          color: var(--ts-subtle);
          font-weight: var(--ts-w-body);
          text-decoration: none;
          opacity: 0;
          transition: opacity var(--ts-m-in) var(--ts-ease), color var(--ts-m-in) var(--ts-ease);
        }
        .ts-legal-heading:hover .ts-legal-anchor,
        .ts-legal-anchor:focus-visible {
          opacity: 1;
          color: var(--ts-link);
        }
        @media (hover: none), (pointer: coarse) {
          .ts-legal-anchor {
            opacity: 1;
            display: inline-flex;
            align-items: center;
            justify-content: center;
            min-width: 44px;
            min-height: 44px;
            padding: 0 12px;
          }
        }
        .ts-legal-table-card {
          margin: 4px 0;
        }
        .ts-legal-prose .ts-card > .ts-table-wrap {
          margin: 0;
          border: 0;
          border-radius: 0;
          background: transparent;
        }
        .ts-legal-table {
          width: 100%;
          border-collapse: collapse;
          font-size: 0.9375rem;
          font-variant-numeric: tabular-nums;
        }
        .ts-legal-table th {
          height: auto;
          padding: 12px 16px;
          border-bottom: 1px solid var(--ts-line);
          background: var(--ts-surface-raised);
          color: var(--ts-muted);
          font-size: 0.875rem;
          font-weight: var(--ts-w-medium);
          text-align: left;
          white-space: nowrap;
        }
        .ts-legal-table td {
          height: auto;
          padding: 12px 16px;
          border-bottom: 1px solid var(--ts-line);
          color: var(--ts-ink-body);
          line-height: 1.55;
          vertical-align: top;
        }
        .ts-legal-table tbody tr:last-child td {
          border-bottom: 0;
        }
        .ts-legal-table code {
          font-size: 0.875rem;
          white-space: nowrap;
        }
        .ts-legal-callout {
          flex-direction: column;
          align-items: flex-start;
          gap: 10px;
          padding: 16px 20px;
          font-size: 0.9375rem;
          line-height: 1.6;
        }
        .ts-legal-callout-title {
          margin: 0;
          color: var(--ts-ink);
          font-size: 1rem;
          font-weight: var(--ts-w-medium);
        }
        .ts-legal-contact {
          align-items: center;
          flex-wrap: wrap;
          gap: 16px;
          padding: 18px 20px;
        }
        .ts-legal-contact-body {
          display: flex;
          flex-direction: column;
          gap: 4px;
          flex: 1 1 260px;
          min-width: 0;
        }
        .ts-legal-contact-title {
          margin: 0;
          color: var(--ts-ink);
          font-size: 0.9375rem;
          font-weight: var(--ts-w-medium);
        }
        .ts-legal-contact-text {
          margin: 0;
          color: var(--ts-ink-body);
          font-size: var(--ts-t-ui);
          line-height: 1.5;
        }
        .ts-legal-contact-action {
          flex-shrink: 0;
        }
        .ts-legal-pager {
          display: grid;
          grid-template-columns: repeat(2, minmax(0, 1fr));
          gap: 16px;
          padding-top: 24px;
          border-top: 1px solid var(--ts-line);
        }
        .ts-legal-pager-card {
          display: flex;
          flex-direction: column;
          gap: 6px;
          padding: 16px 20px;
          text-decoration: none;
        }
        .ts-legal-pager-card:hover .ts-legal-pager-title {
          color: var(--ts-link);
          text-decoration: underline;
          text-underline-offset: 3px;
        }
        .ts-legal-pager-next {
          align-items: flex-end;
          text-align: right;
        }
        .ts-legal-pager-dir {
          display: inline-flex;
          align-items: center;
          gap: 6px;
          color: var(--ts-muted);
          font-size: var(--ts-t-label);
          font-weight: var(--ts-w-medium);
        }
        .ts-legal-pager-title {
          color: var(--ts-ink);
          font-size: 1rem;
          font-weight: var(--ts-w-medium);
        }
        @media (max-width: 1024px) {
          .ts-legal-grid {
            grid-template-columns: minmax(0, 1fr);
            gap: 0;
          }
          .ts-legal-rail {
            display: none;
          }
          .ts-legal-column {
            grid-column: 1 / -1;
            width: 100%;
            justify-self: center;
            gap: 20px;
          }
          .ts-legal-print-mobile {
            display: inline-flex;
            min-height: 44px;
          }
          .ts-legal-anchor {
            opacity: 1;
            min-width: 44px;
            min-height: 44px;
            text-align: center;
          }
          .ts-legal-mobile-tabs {
            display: flex;
          }
          .ts-legal-toc-mobile {
            display: block;
          }
          .legal-page .ts-site-footer-grid {
            grid-template-columns: repeat(2, minmax(0, 1fr));
          }
          .legal-page .ts-site-footer-brand {
            grid-column: 1 / -1;
          }
        }
        @media (max-width: 959px) {
          .legal-page .ts-site-nav,
          .legal-page .ts-site-signin,
          .legal-page .ts-site-header-actions > .ts-btn-primary,
          .legal-page .ts-site-header-actions > .ts-theme-toggle {
            display: none;
          }
          .legal-page .ts-site-menu-toggle {
            display: inline-flex;
            min-width: 44px;
            min-height: 44px;
          }
          .legal-page .ts-site-mobile-nav {
            display: flex;
            flex-direction: column;
            gap: 16px;
            border-top: 1px solid var(--ts-line);
            background: var(--ts-bg);
            padding: 16px var(--ts-gutter) 20px;
          }
          .legal-page .ts-site-mobile-links {
            display: flex;
            flex-direction: column;
            gap: 4px;
          }
          .legal-page .ts-site-mobile-link {
            display: flex;
            align-items: center;
            min-height: 44px;
            padding: 0 12px;
            border-radius: var(--ts-r-md);
            color: var(--ts-ink-body);
            font-size: 0.9375rem;
            font-weight: var(--ts-w-medium);
            text-decoration: none;
          }
          .legal-page .ts-site-mobile-link:hover,
          .legal-page .ts-site-mobile-link.is-active {
            background: var(--ts-hover);
            color: var(--ts-ink);
          }
          .legal-page .ts-site-mobile-actions {
            display: flex;
            flex-direction: column;
            gap: 10px;
            padding-top: 12px;
            border-top: 1px solid var(--ts-line);
          }
        }
        @media (max-width: 640px) {
          .ts-legal-summary-grid,
          .ts-legal-pager {
            grid-template-columns: minmax(0, 1fr);
          }
          .ts-legal-pager-next {
            align-items: flex-start;
            text-align: left;
          }
          .ts-legal-contact-action {
            width: 100%;
            justify-content: center;
          }
          .legal-page .ts-site-footer-grid {
            grid-template-columns: minmax(0, 1fr);
          }
          .legal-page .ts-site-footer-list a {
            display: inline-flex;
            align-items: center;
            min-height: 44px;
          }
        }
        @media (prefers-reduced-motion: reduce) {
          .ts-legal-doc-link,
          .ts-legal-toc-link,
          .ts-legal-anchor {
            transition: none;
          }
        }
        @media print {
          html,
          body.legal-page {
            background: #ffffff !important;
            color: #111111 !important;
            font-size: 11pt;
          }
          .skip-link,
          .ts-site-header,
          .ts-site-footer,
          .ts-legal-rail,
          .ts-legal-mobile-tabs,
          .ts-legal-toc-mobile,
          .ts-legal-pager,
          .ts-legal-anchor,
          .ts-legal-top,
          .ts-legal-print-mobile,
          .ts-legal-print-btn {
            display: none !important;
          }
          .ts-legal-main {
            padding: 0;
            background: #ffffff;
          }
          .ts-legal-grid {
            display: block;
          }
          .ts-legal-column {
            max-width: 100%;
          }
          .ts-legal-title,
          .ts-legal-heading,
          .ts-legal-prose,
          .ts-legal-prose strong,
          .ts-legal-summary-title,
          .ts-legal-summary-item dd,
          .ts-legal-table td,
          .ts-legal-table th {
            color: #111111 !important;
          }
          .ts-legal-lead,
          .ts-legal-meta-bar,
          .ts-legal-summary-item dt,
          .ts-legal-heading-num {
            color: #444444 !important;
          }
          .ts-legal-prose {
            font-size: 11pt;
            line-height: 1.5;
          }
          .ts-card,
          .ts-callout,
          .ts-legal-date-badge,
          .ts-status-pill {
            background: #ffffff !important;
            border-color: #cccccc !important;
            box-shadow: none !important;
            break-inside: avoid;
          }
          .ts-legal-heading,
          .ts-legal-title {
            break-after: avoid;
          }
          .ts-legal-date-badge,
          .ts-legal-date-meta,
          .ts-legal-contact-text,
          .ts-legal-contact-title,
          .ts-legal-prose a {
            color: #111111 !important;
          }
          .ts-legal-table tr {
            break-inside: avoid;
          }
          .ts-legal-prose a[href^="http"]::after {
            content: " (" attr(href) ")";
            font-size: 10pt;
            color: #444444;
          }
        }
        </style>
        """);
}
