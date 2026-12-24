// Pure rules of Settings > Privacy (views/settings.js): what the page shows while Offline is on, and which switches follow a change.
// The host decides for real (NetPolicy in Core); this only keeps the page honest. No DOM, no host calls, so ui-logic-check can test it.

/** The sources of game info next to Steam. */
export const STORE_SWITCHES = ['netMicrosoftStore', 'netGog', 'netWikipedia'];

/** The switches Offline overrides: every setting of the page except Offline itself. */
export const NET_KEYS = ['selfUpdateCheck', 'netCatalog', 'catalogUpdateCheck', 'pluginAutoUpdate', 'netSystemUpdates', 'onlineArtwork', ...STORE_SWITCHES, 'netSaves'];

// As NetPolicy in Core: with "Cover & game info" off the sources of game info connect no more, except the Microsoft Store and GOG, which
// bring age ratings, while parental controls are on.
const heldByArtwork = (settings, key, parentalOn) =>
  STORE_SWITCHES.includes(key) && settings?.onlineArtwork === false && !(parentalOn && key !== 'netWikipedia');

/** Is the switch shown as on? Offline shows every switch below it as off, as "Cover & game info" off does for the sources it stops. */
export const privacyShown = (settings, key, parentalOn = false) =>
  key === 'offline' ? !!settings?.offline : !settings?.offline && !!settings?.[key] && !heldByArtwork(settings, key, parentalOn);

/**
 * Can the switch be changed? Not while Offline is on (except Offline itself), the plugin update search not while the catalog is off, the
 * automatic update not while the search is off, a source of game info not while "Cover & game info" off stops it.
 */
export const privacyDisabled = (settings, key, parentalOn = false) => {
  if (key === 'offline') return false;
  if (settings?.offline) return true;
  if (heldByArtwork(settings, key, parentalOn)) return true;
  if (key === 'pluginAutoUpdate') return settings?.netCatalog === false || settings?.catalogUpdateCheck === false;
  return key === 'catalogUpdateCheck' && settings?.netCatalog === false;
};

/**
 * Why the switch cannot be changed, for the message: 'offline' (Offline is on), 'artwork' ("Cover & game info" is off), 'catalog' (the
 * catalog is off) or 'search' (the plugin update search is off); null when it can be changed. Offline wins, then the others.
 */
export const privacyDisabledReason = (settings, key, parentalOn = false) => {
  if (key === 'offline') return null;
  if (settings?.offline) return 'offline';
  if (heldByArtwork(settings, key, parentalOn)) return 'artwork';
  if (settings?.netCatalog === false && (key === 'catalogUpdateCheck' || key === 'pluginAutoUpdate')) return 'catalog';
  if (key === 'pluginAutoUpdate' && settings?.catalogUpdateCheck === false) return 'search';
  return null;
};

/** Other values that change with a switch (the host does the same when it saves): no plugin update search, no automatic plugin update. */
export const privacyAfter = (key, value) => ((key === 'netCatalog' || key === 'catalogUpdateCheck') && !value ? { pluginAutoUpdate: false } : {});

/** The wizard's update choices: the sub-option (automatic plugin updates) only counts while the plugins are updated at all. */
export const updateChoices = (choices) => ({
  selfUpdateCheck: !!choices.selfUpdateCheck,
  catalogUpdateCheck: !!choices.catalogUpdateCheck,
  pluginAutoUpdate: !!choices.catalogUpdateCheck && !!choices.pluginAutoUpdate
});

/**
 * The settings that open a listener on the network (phone connection, MCP, MCP in the home network). Switching one ON takes the parents' code
 * with parental controls on (host: NetworkListeners, action "networkListener"); switching off stays free.
 */
export const LISTENER_KEYS = ['remoteEnabled', 'mcpEnabled', 'mcpLan'];
export const listenerNeedsParent = (key, turningOn, parentalOn) => !!turningOn && !!parentalOn && LISTENER_KEYS.includes(key);

/**
 * A new pairing code (the QR code of the pairing page) takes the parents' code with parental controls on (host: PairingGrant, action
 * "remotePair"); showing the current code and parental controls off stay as they were.
 */
export const pairingNeedsParent = (newCode, parentalOn) => !!newCode && !!parentalOn;
