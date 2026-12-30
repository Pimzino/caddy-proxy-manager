import { useEffect, useRef, useState } from 'react';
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
  const box = useRef<HTMLInputElement>(null);
  const data = listing.data;
  const go = (path: string) => {
    setTyped(null);
    if (path === at.path && !at.nearest) void listing.refetch();
    else setAt({ path, nearest: false });
    list.current?.focus();
  };
  // Text in the box that was not opened yet: "this folder" would be another one than the box shows.
  const pending = typed !== null && typed.trim() !== (data?.path ?? '');
  const same = (a: string, b: string) => a.replace(/[\\/]+$/, '').toLowerCase() === b.replace(/[\\/]+$/, '').toLowerCase();
  const missing = pick === 'folder' && at.nearest && start !== '' && data && !same(data.path, start);
  // The end of a long path names the folder that is open.
  useEffect(() => {
    if (box.current && typed === null) box.current.scrollLeft = box.current.scrollWidth;
  }, [data?.path, typed]);
  const files = data?.entries.some((e) => !e.folder);

  const up = listing.isError ? 'Show drives' : 'Up one level';

  return (
    <Dialog
      open
      onClose={onClose}
      size="lg"
      title={pick === 'folder' ? 'Choose a folder on the server' : 'Choose a file on the server'}
      description={pick === 'file' ? `Select a file to use it.${extensions ? ` Shows folders and ${extensions.join(', ')} files.` : ''}` : undefined}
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
          <Button iconOnly aria-label={up} title={up} icon={<ArrowUp size={14} />} disabled={data?.parent == null && !listing.isError} onClick={() => go(data?.parent ?? '')} />
          <Input
            ref={box}
            mono
            spellCheck={false}
            aria-label="Folder"
            className="min-w-0 flex-1"
            placeholder="This server’s drives"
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
        {pending ? (
          <p className="text-xs text-fg-subtle">Select Go to open the path you entered.</p>
        ) : (
          isAdmin && <p className="text-xs text-fg-subtle">{'For a network share, enter \\\\server\\share and select Go.'}</p>
        )}
        {missing && (
          <Callout tone="info">
            {start} does not exist yet. Showing {data.path || 'the drives'}. To keep the path you typed, select Cancel.
          </Callout>
        )}
        <div
          ref={list}
          role="region"
          aria-label={data?.path ? `Contents of ${data.path}` : 'Drives'}
          tabIndex={-1}
          aria-busy={listing.isFetching}
          className="h-80 overflow-y-auto rounded-md border border-border focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-ring"
        >
          {listing.isError && (
            <Callout tone="danger" title="This folder cannot be opened" className="m-3">
              {errorMessage(listing.error)}
            </Callout>
          )}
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
                    title={e.name}
                    className="flex min-h-11 w-full items-center gap-2 px-3 py-1.5 sm:min-h-8 text-left text-sm text-fg hover:bg-surface-2 focus-visible:bg-surface-2 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-ring"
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
            <p className="p-6 text-center text-sm text-fg-subtle">{pick === 'folder' ? `No subfolders. Files are not shown here.${data.problem ? '' : ' You can use this folder.'}` : 'No folders or matching files in here.'}</p>
          )}
        </div>
        {data?.truncated && <p className="text-xs text-fg-subtle">Only the first {data.entries.length} entries are shown. Enter the path above to open a folder that is missing.</p>}
        {data?.path === '' && pick === 'folder' && <p className="text-xs text-fg-subtle">Open a drive, then choose a folder.</p>}
        {data?.problem && data.path !== '' && <p className="text-xs text-fg-subtle">{data.problem}</p>}
        {data && !data.problem && pick === 'file' && !files && data.entries.length > 0 && <p className="text-xs text-fg-subtle">No matching files in this folder.</p>}
      </div>
    </Dialog>
  );
}
