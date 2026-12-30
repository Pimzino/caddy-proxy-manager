import { useRef, useState } from 'react';
import { ArrowUp, ChevronRight, File, Folder, FolderOpen, HardDrive } from 'lucide-react';
import { errorMessage } from '@/api/client';
import { useBrowseFiles, useMe } from '@/api/hooks';
import { Button, Callout, Dialog, Input, Spinner, type InputProps } from '@/components/ui';

export interface ServerPathInputProps extends Omit<InputProps, 'value' | 'onChange' | 'type' | 'mono' | 'leading' | 'trailing'> {
  value: string | null | undefined;
  onValueChange: (path: string) => void;
  pick: 'folder' | 'file';
  /** File name extensions to list, e.g. ['.pem']; unset = every file. */
  extensions?: string[];
  /** The path is served to visitors: offer only what the server accepts there. The other fields can be browsed by admins only. */
  website?: boolean;
}

/** A path on the server: typed, or chosen with Browse (the browser's own file dialog would show the visitor's computer). */
export function ServerPathInput({ value, onValueChange, pick, extensions, website = false, disabled, className, ...rest }: ServerPathInputProps) {
  const [open, setOpen] = useState(false);
  const role = useMe().data?.role;
  const canBrowse = role === 'admin' || (website && role === 'operator');
  return (
    <div className="flex gap-2">
      <Input {...rest} mono spellCheck={false} className={className} value={value ?? ''} onChange={(e) => onValueChange(e.target.value)} disabled={disabled} />
      {canBrowse && (
        <Button icon={<FolderOpen size={14} />} onClick={() => setOpen(true)} disabled={disabled} aria-haspopup="dialog">
          Browse
        </Button>
      )}
      {open && (
        <ServerPathDialog
          start={value?.trim() ?? ''}
          pick={pick}
          extensions={extensions}
          website={website}
          isAdmin={role === 'admin'}
          onClose={() => setOpen(false)}
          onPick={(path) => {
            onValueChange(path);
            setOpen(false);
          }}
        />
      )}
    </div>
  );
}

function ServerPathDialog({
  start,
  pick,
  extensions,
  website,
  isAdmin,
  onClose,
  onPick,
}: {
  start: string;
  pick: 'folder' | 'file';
  extensions?: string[];
  website: boolean;
  isAdmin: boolean;
  onClose: () => void;
  onPick: (path: string) => void;
}) {
  // `nearest` only for the value the field had: a path typed here that does not exist is reported.
  const [at, setAt] = useState({ path: start, nearest: true });
  const listing = useBrowseFiles({ path: at.path, nearest: at.nearest, website, extensions: pick === 'file' ? (extensions ?? []) : null });
  const [typed, setTyped] = useState<string | null>(null);
  const list = useRef<HTMLDivElement>(null);
  const data = listing.data;
  const go = (path: string) => {
    setTyped(null);
    if (path === at.path && !at.nearest) void listing.refetch();
    else setAt({ path, nearest: false });
    list.current?.focus();
  };
  // Text in the box that was not opened yet: "this folder" would be another one than the box shows.
  const pending = typed !== null && typed.trim() !== (data?.path ?? '');
  const files = data?.entries.some((e) => !e.folder);

  return (
    <Dialog
      open
      onClose={onClose}
      size="lg"
      title={pick === 'folder' ? 'Choose a folder on the server' : 'Choose a file on the server'}
      description={pick === 'file' && extensions ? `Shows folders and ${extensions.join(', ')} files.` : undefined}
      footer={
        <>
          <Button onClick={onClose}>Cancel</Button>
          {pick === 'folder' && (
            <Button variant="primary" disabled={!data || !!data.problem || listing.isFetching || pending} onClick={() => data && onPick(data.path)}>
              Use this folder
            </Button>
          )}
        </>
      }
    >
      <div className="flex flex-col gap-3">
        <div className="flex gap-2">
          <Button iconOnly aria-label="Up one level" title="Up one level" icon={<ArrowUp size={14} />} disabled={data?.parent == null && !listing.isError} onClick={() => go(data?.parent ?? '')} />
          <Input
            mono
            spellCheck={false}
            aria-label="Folder"
            className="min-w-0 flex-1"
            placeholder={isAdmin ? 'This server’s drives. For a share, enter \\\\server\\share' : 'This server’s drives'}
            value={typed ?? data?.path ?? at.path}
            onChange={(e) => setTyped(e.target.value)}
            onKeyDown={(e) => {
              if (e.key !== 'Enter') return;
              e.preventDefault();
              go(e.currentTarget.value.trim());
            }}
          />
          <Button onClick={() => go((typed ?? at.path).trim())} disabled={typed === null && !listing.isError}>
            Go
          </Button>
        </div>
        {listing.isError && (
          <Callout tone="danger" title="This folder cannot be opened">
            {errorMessage(listing.error)}
          </Callout>
        )}
        <div ref={list} tabIndex={-1} aria-busy={listing.isFetching} className="h-80 overflow-y-auto rounded-md border border-border focus:outline-none">
          {!data && !listing.isError && (
            <div className="flex h-full items-center justify-center">
              <Spinner />
            </div>
          )}
          {data && (
            <ul>
              {data.entries.map((e) => (
                <li key={e.path}>
                  <button
                    type="button"
                    onClick={() => (e.folder ? go(e.path) : onPick(e.path))}
                    className="flex w-full items-center gap-2 px-3 py-1.5 text-left text-sm text-fg hover:bg-surface-2 focus-visible:bg-surface-2 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-ring"
                  >
                    {data.path === '' ? (
                      <HardDrive size={14} className="shrink-0 text-fg-subtle" aria-hidden />
                    ) : e.folder ? (
                      <Folder size={14} className="shrink-0 text-accent-text" aria-hidden />
                    ) : (
                      <File size={14} className="shrink-0 text-fg-subtle" aria-hidden />
                    )}
                    <span className="min-w-0 flex-1 truncate">{e.name}</span>
                    {e.folder && <ChevronRight size={14} className="shrink-0 text-fg-subtle" aria-hidden />}
                  </button>
                </li>
              ))}
            </ul>
          )}
          {data?.entries.length === 0 && (
            <p className="p-6 text-center text-sm text-fg-subtle">{pick === 'folder' ? 'No folders in here.' : 'No folders or matching files in here.'}</p>
          )}
        </div>
        {pending && <p className="text-xs text-fg-subtle">Select Go to open the path you entered.</p>}
        {data?.truncated && <p className="text-xs text-fg-subtle">Only the first {data.entries.length} entries are shown. Enter the path above to open a folder that is missing.</p>}
        {data?.problem && data.path !== '' && <p className="text-xs text-fg-subtle">{data.problem}</p>}
        {data && !data.problem && pick === 'file' && !files && data.entries.length > 0 && <p className="text-xs text-fg-subtle">No matching files in this folder.</p>}
      </div>
    </Dialog>
  );
}
