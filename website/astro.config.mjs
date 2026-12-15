// @ts-check
import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';
import starlightThemeBlack from 'starlight-theme-black';

// https://astro.build/config
export default defineConfig({
	site: 'https://neftedollar.com',
	base: '/orleans-fsharp',
	trailingSlash: 'always',
	redirects: {
		'/grain-definition': '/orleans-fsharp/legacy/grain-definition/',
		'/redis-example': '/orleans-fsharp/legacy/redis-example/',
	},
	integrations: [
		starlight({
			title: 'Orleans.FSharp',
			description: 'Idiomatic F# API for Microsoft Orleans',
			// Markdown mirrors keep their H1 so docs/ remains readable on GitHub.
			// Render only the breadcrumb here to avoid a duplicate H1 and repeated lede.
			components: {
				PageTitle: './src/components/DocBreadcrumb.astro',
			},
			plugins: [starlightThemeBlack({
				footerText: 'Orleans.FSharp is open source on [GitHub](https://github.com/Neftedollar/orleans-fsharp). Documentation is built with [Starlight](https://starlight.astro.build/).',
			})],
			social: [
				{ icon: 'github', label: 'GitHub', href: 'https://github.com/Neftedollar/orleans-fsharp' },
			],
			editLink: {
				baseUrl: 'https://github.com/Neftedollar/orleans-fsharp/edit/main/website/',
			},
				sidebar: [
				{ label: 'Getting Started', link: '/getting-started' },
				{ label: 'Release & Production Status', link: '/release-status' },
				{ label: 'Rolling Updates and Rollback', link: '/rolling-updates' },
				{ label: 'Recipes', link: '/how-to' },
				{ label: 'Examples', link: '/examples' },
				{
					label: 'Functional Runtime',
					items: [
						{ label: 'Overview', link: '/functional-runtime' },
						{ label: 'Contracts and Keys', link: '/functional-grains/contracts' },
						{ label: 'State and Lifecycle', link: '/functional-grains/state-and-lifecycle' },
						{ label: 'Calls and Delivery', link: '/functional-grains/delivery-and-streaming' },
						{ label: 'Placement and Transactions', link: '/functional-grains/placement-and-transactions' },
						{ label: 'Complete Reference', link: '/functional-grains' },
					],
				},
				{
					label: 'Data and Messaging',
					items: [
						{ label: 'Serialization', link: '/serialization' },
						{ label: 'Streaming', link: '/streaming' },
						{ label: 'Event Sourcing', link: '/event-sourcing' },
						{ label: 'Server-Streaming Replies', link: '/streaming-replies' },
					],
				},
				{
					label: 'Hosting and Operations',
					items: [
						{ label: 'Silo Configuration', link: '/silo-configuration' },
						{ label: 'Orleans Dashboard', link: '/dashboard' },
						{ label: 'Client Configuration', link: '/client-configuration' },
						{ label: 'Testing', link: '/testing' },
						{ label: 'Security', link: '/security' },
						{ label: 'Resilience', link: '/resilience' },
						{ label: 'Additional APIs', link: '/advanced' },
						{ label: 'Analyzers', link: '/analyzers' },
						{ label: 'Calling from C#', link: '/calling-from-csharp' },
					],
				},
				{ label: 'API Reference', link: '/api-reference' },
				{ label: 'Orleans Compatibility', link: '/compatibility' },
				{ label: 'Comparison', link: '/comparison' },
				{ label: 'FAQ', link: '/faq' },
				{
					label: 'Legacy Archive (Unsupported)',
					collapsed: true,
					items: [
						{ label: 'Legacy Overview', link: '/legacy' },
						{ label: 'Getting Started', link: '/legacy/getting-started' },
						{ label: 'How To', link: '/legacy/how-to' },
						{ label: 'Grain Definition', link: '/legacy/grain-definition' },
						{ label: 'API Reference', link: '/legacy/api-reference' },
						{ label: 'Migrate from 4.x', link: '/legacy/migration' },
						{ label: 'Event Sourcing', link: '/legacy/event-sourcing' },
						{ label: 'Serialization', link: '/legacy/serialization' },
						{ label: 'Streaming', link: '/legacy/streaming' },
						{ label: 'Testing', link: '/legacy/testing' },
						{ label: 'Advanced Patterns', link: '/legacy/advanced' },
						{ label: 'Resilience', link: '/legacy/resilience' },
						{ label: 'Redis Example', link: '/legacy/redis-example' },
						{ label: 'FAQ', link: '/legacy/faq' },
					],
				},
			],
			customCss: ['./src/styles/custom.css'],
			head: [
				// SEO meta
				{ tag: 'meta', attrs: { name: 'keywords', content: 'fsharp, f#, orleans, dotnet, .net, actors, distributed systems, computation expressions, virtual actors, grains, microsoft orleans, functional programming' } },
				{ tag: 'meta', attrs: { name: 'author', content: 'Orleans.FSharp Contributors' } },
				{ tag: 'link', attrs: { rel: 'mcp-actions', href: '/orleans-fsharp/mcp-actions.json' } },
				{ tag: 'link', attrs: { rel: 'alternate', type: 'text/plain', href: '/orleans-fsharp/llms.txt', title: 'LLMs.txt' } },
				// Open Graph
				{ tag: 'meta', attrs: { property: 'og:type', content: 'website' } },
				{ tag: 'meta', attrs: { property: 'og:site_name', content: 'Orleans.FSharp' } },
				{ tag: 'meta', attrs: { property: 'og:title', content: 'Orleans.FSharp — Idiomatic F# for Microsoft Orleans' } },
				{ tag: 'meta', attrs: { property: 'og:description', content: 'Functional F# actors on Orleans 10: typed API records, grainContract, grainFor, journaledGrainFor, transactions, streams, and snapshots.' } },
				{ tag: 'meta', attrs: { property: 'og:locale', content: 'en_US' } },
				{ tag: 'meta', attrs: { property: 'og:image', content: 'https://neftedollar.com/orleans-fsharp/social-preview.png' } },
				{ tag: 'meta', attrs: { property: 'og:image:width', content: '1280' } },
				{ tag: 'meta', attrs: { property: 'og:image:height', content: '640' } },
				{ tag: 'meta', attrs: { property: 'og:image:alt', content: 'Orleans.FSharp — Idiomatic F# API for Microsoft Orleans' } },
				// Twitter Card
				{ tag: 'meta', attrs: { name: 'twitter:card', content: 'summary_large_image' } },
				{ tag: 'meta', attrs: { name: 'twitter:title', content: 'Orleans.FSharp — Idiomatic F# for Microsoft Orleans' } },
				{ tag: 'meta', attrs: { name: 'twitter:description', content: 'Functional F# actors on Orleans 10: typed API records, grainContract, grainFor, journaledGrainFor, transactions, streams, and snapshots.' } },
				{ tag: 'meta', attrs: { name: 'twitter:image', content: 'https://neftedollar.com/orleans-fsharp/social-preview.png' } },
				// JSON-LD structured data
				{ tag: 'script', attrs: { type: 'application/ld+json' }, content: JSON.stringify({
					"@context": "https://schema.org",
					"@type": "SoftwareSourceCode",
					"name": "Orleans.FSharp",
					"description": "Idiomatic F# API for Microsoft Orleans — computation expressions, not boilerplate",
					"url": "https://neftedollar.com/orleans-fsharp/",
					"codeRepository": "https://github.com/Neftedollar/orleans-fsharp",
					"programmingLanguage": ["F#", "C#"],
					"runtimePlatform": ".NET 10",
					"license": "https://opensource.org/licenses/MIT",
					"operatingSystem": "Cross-platform",
					"applicationCategory": "Developer Tools",
					"keywords": "F#, Orleans, actors, distributed systems, computation expressions"
				})},
				// Agentic search: register high-value navigation actions for browser agents that support navigator.mcpActions.
				{
					tag: 'script',
					attrs: { type: 'application/javascript' },
					content: `(() => {
  if (typeof navigator === 'undefined') return;
  const mcp = navigator.mcpActions;
  if (!mcp || typeof mcp.register !== 'function') return;

  const safeRegister = (action) => {
    try {
      mcp.register(action);
    } catch {
      // Ignore unsupported runtime shapes in draft WebMCP implementations.
    }
  };

  safeRegister({
    id: 'orleans-fsharp-open-getting-started',
    name: 'Open Getting Started',
    description: 'Open the Orleans.FSharp getting started guide.',
    parameters: { type: 'object', properties: {} },
    handler: async () => {
      window.location.assign('/orleans-fsharp/getting-started/');
      return { success: true, url: '/orleans-fsharp/getting-started/' };
    }
  });

  safeRegister({
    id: 'orleans-fsharp-open-api-reference',
    name: 'Open API Reference',
    description: 'Open the Orleans.FSharp API reference documentation.',
    parameters: { type: 'object', properties: {} },
    handler: async () => {
      window.location.assign('/orleans-fsharp/api-reference/');
      return { success: true, url: '/orleans-fsharp/api-reference/' };
    }
  });

  safeRegister({
    id: 'orleans-fsharp-open-github',
    name: 'Open GitHub Repository',
    description: 'Open the Orleans.FSharp GitHub repository.',
    parameters: { type: 'object', properties: {} },
    handler: async () => {
      window.location.assign('https://github.com/Neftedollar/orleans-fsharp');
      return { success: true, url: 'https://github.com/Neftedollar/orleans-fsharp' };
    }
  });
})();`,
				},
			],
		}),
	],
});
