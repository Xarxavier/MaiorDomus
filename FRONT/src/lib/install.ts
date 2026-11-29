/**
 * Commands for the one-line Windows agent installer served by this server at /install.ps1.
 * The origin always comes from the page itself, so the command installs from the server the user
 * is signed in to.
 */

/** Quotes a value as a PowerShell single-quoted literal (nothing inside is expanded). */
export function powerShellLiteral(value: string): string {
  return `'${value.replace(/['‘’‚‛]/g, (quote) => quote + quote)}'`;
}

/** `irm <origin>/install.ps1 | iex`: install or update with the token prompted for (hidden). */
export function installCommand(origin: string): string {
  return `irm ${origin}/install.ps1 | iex`;
}

/**
 * Same installer with the token passed in. Parameters cannot go through `| iex`, so the script is
 * turned into a script block and invoked with -Token.
 */
export function installCommandWithToken(origin: string, token: string): string {
  return `& ([scriptblock]::Create((irm ${origin}/install.ps1))) -Token ${powerShellLiteral(token)}`;
}
