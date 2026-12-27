import type { ProductInfo } from '@/core/config/app-config';
import { ConnectionProduct } from '@/core/services/api.types';

export const PRODUCT_NAMES: Record<ConnectionProduct, string> = {
  chaox: 'Chaox',
  caxadia: 'Caxadia',
  arxtic: 'Arxtic',
  biostox: 'Biostox',
  ayrport: 'Ayrport',
  xygnal: 'Xygnal',
};

interface Permission {
  scope: string;
  label: string;
  detail?: string;
}

interface Permissions {
  read: Permission;
  optional: Permission[];
}

// Display and request only permissions we can explain. Server-side workspace permissions
// can narrow this list further, including when a Team's current plan limits publishing.
export const PERMISSIONS: Record<ConnectionProduct, Permissions> = {
  arxtic: {
    read: {
      scope: 'arxtic.read',
      label: 'Read documents and comments',
      detail: 'Includes document history and source names.',
    },
    optional: [
      { scope: 'arxtic.comment', label: 'Add comments' },
      { scope: 'arxtic.suggest', label: 'Suggest edits and draft new documents' },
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
  },
  biostox: {
    read: {
      scope: 'biostox.read',
      label: 'Read research, follows and saved views',
      detail: 'Includes your personal updates and review history in this workspace.',
    },
    optional: [
      { scope: 'biostox.follow', label: 'Manage your follows and mark updates reviewed' },
      { scope: 'biostox.views', label: 'Save views' },
    ],
  },
  xygnal: {
    read: {
      scope: 'xygnal.read',
      label: 'Read products, opportunities and results',
      detail: 'Includes permitted evidence and source health. Contact details stay private.',
    },
    optional: [
      { scope: 'xygnal.triage', label: 'Add signals and review opportunities' },
      {
        scope: 'xygnal.drafts',
        label: 'Draft actions',
        detail: 'You must approve each send or publication in Xygnal.',
      },
      { scope: 'xygnal.outcomes', label: 'Record outcomes' },
    ],
  },
  ayrport: {
    read: {
      scope: 'ayrport.read',
      label: 'Read the catalog and workspace details',
      detail: 'Includes Studio details and statistics for titles you can edit.',
    },
    optional: [
      {
        scope: 'ayrport.write',
        label: 'Create and edit games, stories, poems, graphics and tracks',
        detail:
          'Reads what is in your titles, also the files of your games, to change them. New titles are private drafts. Uploads count toward your workspace storage limits.',
      },
      {
        scope: 'ayrport.publish',
        label: 'Publish and unpublish titles',
        detail:
          'Can make a title public and change its live listing or active release immediately. Moderators can take it offline.',
      },
    ],
  },
  chaox: {
    read: {
      scope: 'chaox.read',
      label: 'Read simulations and results',
      detail:
        'Includes summaries, metrics, charts and replays. Raw input files and logs stay in Chaox.',
    },
    optional: [
      { scope: 'chaox.source', label: 'Read saved simulation code' },
      { scope: 'chaox.write', label: 'Create and edit private simulations' },
      {
        scope: 'chaox.run',
        label: 'Propose runs and parameter sweeps',
        detail:
          'You review the size and approve each proposal in Chaox before it uses workspace compute.',
      },
    ],
  },
  caxadia: {
    read: {
      scope: 'caxadia.read',
      label: 'Read your network',
      detail:
        'Includes profiles, feeds, conversations and mentions. Private content is limited to this workspace.',
    },
    optional: [
      { scope: 'caxadia.drafts', label: 'Read and create unpublished article drafts' },
      { scope: 'caxadia.post', label: 'Publish posts and replies directly' },
    ],
  },
};

export const STAY_CONNECTED: Permission = {
  scope: 'offline_access',
  label: 'Stay connected for up to 30 days',
  detail: 'Allows access even when you’re away.',
};

/** A registered instance can only request scopes belonging to its canonical product. */
export function connectionDetails(
  app: { product: string; productId?: ConnectionProduct; resource?: string },
  products: ProductInfo[]
) {
  const entry = products.find((p) => p.key === app.product);
  const canonical = entry?.productId ?? app.productId ?? app.product;
  if ((app.productId && app.productId !== canonical) || !Object.hasOwn(PERMISSIONS, canonical))
    return null;
  if (entry?.productId && entry.appUrl && app.resource) {
    try {
      const resource = new URL(app.resource);
      if (
        resource.username ||
        resource.password ||
        resource.origin !== new URL(entry.appUrl).origin
      )
        return null;
    } catch {
      return null;
    }
  }
  const id = canonical as ConnectionProduct;
  const name = entry?.name ?? PRODUCT_NAMES[id];
  return {
    name: app.product === canonical ? name : name + ' (' + app.product + ')',
    permissions: PERMISSIONS[id],
  };
}
