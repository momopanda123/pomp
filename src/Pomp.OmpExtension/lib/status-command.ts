import type { ExtensionCommandContext } from '@oh-my-pi/pi-coding-agent';
import { pick } from './vs-state.ts';

/** Status commands report current state; never imply an argument filtered or changed it. */
export function acceptsNoArguments(command: string, args: string, ctx: ExtensionCommandContext): boolean {
 if (!args.trim()) return true;
 ctx.ui.notify(pick("/{0} 명령은 인수를 받지 않아요.", "/{0} takes no arguments.", command), 'warning');
 return false;
}
