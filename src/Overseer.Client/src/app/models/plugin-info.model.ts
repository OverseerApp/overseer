export type PluginState = 'NotLoaded' | 'Running' | 'Incompatible' | 'Faulted' | 'Degraded' | 'PendingRemoval';

export type PluginInfo = {
  id: string;
  name: string;
  author: string;
  description: string;
  githubRepository: string;
  license: string;
  /** Latest version offered by the plugin source. */
  version?: string;
  installedVersion?: string;
  isInstalled: boolean;
  isUpdateAvailable: boolean;
  /** False for installed plugins the plugin source no longer offers. */
  isAvailableInRegistry: boolean;
  contract?: string;
  state?: PluginState;
  /** Why the plugin is faulted or incompatible. */
  statusMessage?: string;
};

/** A machine that depends on a plugin and is removed when the plugin is uninstalled. */
export type PluginMachine = {
  id: number;
  name: string;
  machineType: string;
};
