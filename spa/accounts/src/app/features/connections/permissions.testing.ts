// Sample responses from the Accounts consent endpoint.
import type { ScopeDescription } from '@/core/services/api.types';
export const guides = {
  arxtic: [
    {
      scope: 'arxtic.read',
      label: 'Read documents and comments',
      detail: 'Includes document history and source names.',
    },
    {
      scope: 'arxtic.comment',
      label: 'Add comments',
    },
    {
      scope: 'arxtic.suggest',
      label: 'Suggest edits and draft new documents',
    },
    {
      scope: 'arxtic.apply',
      label: 'Create projects and documents, edit directly and resolve suggestions',
    },
    {
      scope: 'arxtic.manage',
      label: 'Manage web sources, feeds and live sections',
      detail: "Running live sections can use the workspace's included AI usage.",
    },
  ],
  ayrport: [
    {
      scope: 'ayrport.read',
      label: 'Read the catalog and workspace details',
      detail: 'Includes Studio details and statistics for titles you can edit.',
    },
    {
      scope: 'ayrport.write',
      label: 'Create and edit games, stories, poems, graphics and tracks',
      detail:
        "Reads what is in your titles, also the files of your games, to change them. New titles are private drafts. For an owner of the workspace it can name a draft's price, and nothing goes on sale before the owner publishes it. Uploads count toward your workspace storage limits.",
    },
    {
      scope: 'ayrport.publish',
      label: 'Publish and unpublish titles',
      detail:
        'Can make a title public and change its live listing or active release immediately. Moderators can take it offline.',
    },
  ],
  biostox: [
    {
      scope: 'biostox.read',
      label: 'Read research, follows and saved views',
      detail: 'Includes your personal updates and review history in this workspace.',
    },
    {
      scope: 'biostox.follow',
      label: 'Manage your follows and mark updates reviewed',
    },
    {
      scope: 'biostox.views',
      warning: 'share-views',
      label: 'Save views',
    },
  ],
  caxadia: [
    {
      scope: 'caxadia.read',
      label: 'Read your network',
      detail:
        'Includes profiles, feeds, conversations and mentions. Private content is limited to this workspace.',
    },
    {
      scope: 'caxadia.drafts',
      label: 'Read and create unpublished article drafts',
    },
    {
      scope: 'caxadia.post',
      warning: 'publish',
      label: 'Publish posts and replies directly',
    },
  ],
  chaox: [
    {
      scope: 'chaox.read',
      label: 'Read simulations and results',
      detail:
        'Includes summaries, metrics, charts and replays. Raw input files and logs stay in Chaox.',
    },
    {
      scope: 'chaox.source',
      label: 'Read saved simulation code',
    },
    {
      scope: 'chaox.write',
      label: 'Create and edit private simulations',
    },
    {
      scope: 'chaox.run',
      label: 'Propose runs and parameter sweeps',
      detail:
        'You review the size and approve each proposal in Chaox before it uses workspace compute.',
    },
  ],
  xygnal: [
    {
      scope: 'xygnal.read',
      label: 'Read products, opportunities and results',
      detail: 'Includes permitted evidence and source health. Contact details stay private.',
    },
    {
      scope: 'xygnal.triage',
      label: 'Add signals and review opportunities',
    },
    {
      scope: 'xygnal.drafts',
      label: 'Draft actions',
      detail: 'You must approve each send or publication in Xygnal.',
    },
    {
      scope: 'xygnal.outcomes',
      label: 'Record outcomes',
    },
  ],
} satisfies Record<string, ScopeDescription[]>;
