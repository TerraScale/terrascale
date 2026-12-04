import { defineConfig } from 'vitepress'

export default defineConfig({
  lang: 'en-US',
  title: 'TerraScale Docs',
  description: 'Hybrid document and SQL database with realtime, webhooks, auth, files and billing on terrascale.tech.',
  appearance: 'dark',
  cleanUrls: true,
  lastUpdated: false,
  sitemap: {
    hostname: 'https://docs.terrascale.tech'
  },
  head: [
    ['link', { rel: 'icon', type: 'image/svg+xml', href: '/logo-icon-blue.svg' }],
    ['meta', { name: 'theme-color', content: '#2158e8' }],
    ['meta', { property: 'og:type', content: 'website' }],
    ['meta', { property: 'og:site_name', content: 'TerraScale Docs' }],
    ['meta', { property: 'og:url', content: 'https://docs.terrascale.tech' }]
  ],
  themeConfig: {
    logo: {
      light: '/logo-terrascale-black.svg',
      dark: '/logo-terrascale-white.svg',
      alt: 'TerraScale'
    },
    siteTitle: false,
    nav: [
      { text: 'Quickstart', link: '/quickstart' },
      { text: 'Database', link: '/data-model' },
      {
        text: 'SDKs',
        items: [
          { text: '.NET', link: '/sdk-dotnet' },
          { text: 'TypeScript', link: '/sdk-typescript' }
        ]
      },
      { text: 'Architecture', link: '/architecture' },
      { text: 'API Reference', link: 'https://terrascale.tech/api/docs' },
      { text: 'Console', link: 'https://terrascale.tech/app' }
    ],
    sidebar: [
      {
        text: 'Getting Started',
        items: [
          { text: 'Introduction', link: '/' },
          { text: 'Quickstart', link: '/quickstart' }
        ]
      },
      {
        text: 'Database Engine',
        items: [
          { text: 'Data Model', link: '/data-model' },
          { text: 'Querying', link: '/querying' },
          { text: 'Realtime', link: '/realtime' }
        ]
      },
      {
        text: 'SDKs',
        items: [
          { text: '.NET SDK', link: '/sdk-dotnet' },
          { text: 'TypeScript SDK', link: '/sdk-typescript' }
        ]
      },
      {
        text: 'Platform',
        items: [
          { text: 'Auth & Billing', link: '/auth-and-billing' },
          { text: 'Files', link: '/files' },
          { text: 'Webhooks', link: '/webhooks' },
          { text: 'Operations', link: '/operations' }
        ]
      },
      {
        text: 'Architecture',
        items: [
          { text: 'Architecture & Configuration', link: '/architecture' }
        ]
      }
    ],
    search: {
      provider: 'local'
    },
    outline: {
      level: [2, 3],
      label: 'On this page'
    },
    footer: {
      message: 'Hybrid document + SQL database, auth, files and billing on terrascale.tech.',
      copyright: 'Copyright 2026 TerraScale'
    }
  }
})
