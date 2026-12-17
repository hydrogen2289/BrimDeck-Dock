using BrimDeck.Native;
using Jint;

// Runs the injected player bridge against a mocked client store in a JavaScript engine.
// Each Execute call ends by running pending promise jobs, which stands in for a turn of the page's event loop.
internal static class NeteaseBridgeTests
{
    public static void Run(Action<string, bool> check)
    {
        Engine Page()
        {
            var engine = new Engine();
            engine.SetValue("__check", new Action<bool, string>((ok, name) => check("Bridge: " + name, ok)));
            engine.SetValue("SCRIPT", NeteaseCdpConnection.BridgeScript);
            engine.Execute("""
                globalThis.window = globalThis;
                function check(test, name) { __check(!!test, name); }
                const run = () => (0, eval)(SCRIPT);
                """);
            return engine;
        }

        var page = Page();
        page.Execute("""
            const actions=[], pushes=[], listeners={}, subscribers=[];
            const p={resourceTrackId:42,resourceName:'Song',resourceArtists:[{name:'Artist'}],curTrack:{duration:201000,album:{name:'Album'}},playingState:1,playingMode:'playCycle'};
            const store={getState:()=>({playing:p}),subscribe:f=>{subscribers.push(f);return()=>{}},dispatch:a=>actions.push(a)};
            const player={subscribePlayStatus:({type,callback})=>{(listeners[type]??=[]).push(callback)}};
            const loader={c:{one:{exports:{a:{getStore:()=>store.getState(),getDispatch:()=>store.dispatch,app:{_store:store}}}},two:{exports:{AudioPlayer:player}},three:{exports:{b:{lastPlaying:{get:()=>Promise.resolve({trackId:42,current:57})}}}}}};
            let clock=100000;
            globalThis.performance={now:()=>2000}; Date.now=()=>clock;
            globalThis.__brimDeckMediaPush=s=>pushes.push(JSON.parse(s));
            globalThis.webpackJsonp={push:entry=>{ for(const module of Object.values(entry[1])) module({}, {}, loader); }};
            globalThis._enterAppTime=1000;
            const early=!run().ready && subscribers.length===0;
            delete globalThis._enterAppTime;
            let result=run();
            check(early && result.ready && result.snapshot.songId==='42' && result.snapshot.durationMs===201000,'waits for window initialization then attaches store without DOM traversal');
            """);
        page.Execute("""
            const initialPos=pushes.at(-1).positionMs===57000;
            result=run();
            check(initialPos && listeners.playprogress.length===1 && subscribers.length===1,'reads initial paused position and avoids duplicate subscriptions on reconnect');
            const cmd=__brimDeckMusicV2.command;
            const seekOk=cmd({command:'seek',seconds:80,songId:'42'}).dispatched && actions.at(-1).type==='playing/setPlayingPosition' && actions.at(-1).payload.duration===80;
            const before=actions.length;
            const seekGuards=!cmd({command:'seek',seconds:80,songId:'43'}).dispatched && actions.length===before && !cmd({command:'seek',seconds:202,songId:'42'}).dispatched;
            check(seekOk && seekGuards,'seek dispatches seconds and rejects stale song id or out-of-range target');
            const shuffleOk=cmd({command:'shuffle'}).dispatched && actions.at(-1).payload.playingMode==='playRandom';
            const repeatOk=cmd({command:'repeat'}).dispatched && actions.at(-1).payload.playingMode==='playOneCycle';
            const modeOk=cmd({command:'mode',mode:'playOrder'}).dispatched && actions.at(-1).payload.playingMode==='playOrder';
            p.playingMode='playRandom';
            const repeatFromShuffle=cmd({command:'repeat'}).dispatched && actions.at(-1).payload.playingMode==='playCycle';
            check(shuffleOk && repeatOk && modeOk && repeatFromShuffle,'shuffle, repeat and combined mode commands map to client playback modes');
            const resumeOk=cmd({command:'toggle'}).dispatched && actions.at(-1).type==='playing/resume';
            p.playingState=2;
            const pauseOk=cmd({command:'toggle'}).dispatched && actions.at(-1).type==='playing/pause';
            check(resumeOk && pauseOk && !cmd({command:'deleteAccount'}).dispatched,'toggle dispatches resume/pause and unknown commands are rejected');
            p.playingMode='playFm';
            check(!cmd({command:'mode',mode:'playRandom'}).dispatched && !cmd({command:'previous'}).dispatched && !cmd({command:'shuffle'}).dispatched && !cmd({command:'repeat'}).dispatched,'private FM rejects previous and playback mode changes');
            p.playingMode='playCycle';
            listeners.seek[0]({playId:'42_audio',position:80,code:0});
            const seekUpdated=pushes.at(-1).positionMs===80000;
            listeners.seek[0]({playId:'41_old',position:150,code:0});
            const oldIgnored=pushes.at(-1).positionMs===80000;
            p.resourceTrackId=43;p.resourceName='Next';subscribers[0]();
            check(seekUpdated && oldIgnored && pushes.at(-1).positionMs===null && pushes.at(-1).songId==='43','seek updates timeline, ignores stale track events, and clears anchor on track change');
            __brimDeckMusicV2.detach('__brimDeckMediaPush');const previous=pushes.length;
            listeners.seek[0]({playId:'43_audio',position:30,code:0});
            check(pushes.length===previous,'detached bridge sends no events');
            let activePushes=0,stalePushes=0;
            globalThis.activeClient=()=>activePushes++; globalThis.crashedClient=()=>stalePushes++;
            const bridge=__brimDeckMusicV2;
            bridge.attach('activeClient');bridge.attach('crashedClient');
            const staleCount=stalePushes;
            clock+=60000;bridge.keepalive('activeClient');clock+=40000;bridge.keepalive('activeClient');
            const activeCount=activePushes;
            listeners.seek[0]({playId:'43_audio',position:31,code:0});
            check(stalePushes===staleCount && activePushes===activeCount+1 && bridge.attach('crashedClient').ready && subscribers.length===1 && listeners.playprogress.length===1,'expired crashed client is pruned and reconnects without duplicating subscriptions');
            let restarted=true;
            for(let i=0;i<100;i++) { clock+=100000;bridge.keepalive('activeClient');const name='restart'+i;globalThis[name]=()=>{};restarted&&=bridge.attach(name).ready; }
            check(restarted,'repeated abnormal exits cannot exhaust the client subscription limit');
            """);

        // After a restart the client reports the paused state before the restored track id.
        var restored = Page();
        restored.Execute("""
            const pushes=[], subscribers=[];
            const q={resourceName:'',playingState:1,playingMode:'playCycle',curTrack:{duration:201000,album:{}}};
            const store={getState:()=>({playing:q}),subscribe:f=>{subscribers.push(f);return()=>{}},dispatch:()=>{}};
            const loader={c:{one:{exports:{a:{getStore:()=>store.getState(),getDispatch:()=>store.dispatch,app:{_store:store}}}},three:{exports:{b:{lastPlaying:{get:()=>Promise.resolve({trackId:'77',current:39})}}}}}};
            globalThis.performance={now:()=>2000}; Date.now=()=>1;
            globalThis.__brimDeckMediaPush=s=>pushes.push(JSON.parse(s));
            globalThis.webpackJsonp={push:entry=>{ for(const module of Object.values(entry[1])) module({}, {}, loader); }};
            globalThis.__attached = run().ready;
            """);
        restored.Execute("""
            globalThis.__noPos = pushes.at(-1).positionMs===null;
            q.resourceTrackId='77'; q.resourceName='Restored'; subscribers[0]();
            """);
        restored.Execute("check(__attached && __noPos && pushes.at(-1).positionMs===39000 && pushes.at(-1).songId==='77','restored paused position waits for track id before reading storage');");

        // Liking uses the client's own liked songs and toggle; a bridge left by an earlier BrimDeck stops pushing.
        var liking = Page();
        liking.Execute("""
            const actions=[], pushes=[], subscribers=[], released=[];
            const s={playing:{resourceTrackId:'42',resourceName:'Song',resourceType:'track',resourceArtists:[{name:'Artist'}],curTrack:{duration:200000,album:{name:'Album'}},playingState:2,playingMode:'playCycle'},
              'async:hostResource':{likeTracksMap:{'42':true}},host:{uid:7},app:{isOnline:true}};
            const store={getState:()=>s,subscribe:f=>{subscribers.push(f);return()=>{}},dispatch:a=>actions.push(a)};
            const loader={c:{one:{exports:{a:{getStore:()=>store.getState(),getDispatch:()=>store.dispatch,app:{_store:store}}}}}};
            globalThis.performance={now:()=>2000}; Date.now=()=>1;
            globalThis.__brimDeckMediaPush=x=>pushes.push(JSON.parse(x));
            globalThis.__brimDeckMediaPush_0123456789abcdef0123456789abcdef=()=>{};
            globalThis.__brimDeckMusicV1={version:1,detach:name=>released.push(name)};
            globalThis.webpackJsonp={push:entry=>{ for(const module of Object.values(entry[1])) module({}, {}, loader); }};
            const result=run();
            check(released.includes('__brimDeckMediaPush') && released.includes('__brimDeckMediaPush_0123456789abcdef0123456789abcdef') && __brimDeckMusicV2.version===2 && __brimDeckMusicV1.version===1,'V2 bridge installs beside V1 and releases earlier bridge clients');
            const cmd=__brimDeckMusicV2.command;
            const likeOk=cmd({command:'like',songId:'42'}).dispatched && actions.at(-1).type==='async:hostResource/setLikeCurPlayingTrack';
            const count=actions.length;
            const staleRejected=!cmd({command:'like',songId:'41'}).dispatched && actions.length===count;
            check(likeOk && staleRejected,'like dispatches for the current song and rejects stale song ids');
            s['async:hostResource'].likeTracksMap={}; subscribers[0]();
            check(result.ready && result.snapshot.canLike && result.snapshot.liked && pushes.at(-1).canLike && pushes.at(-1).liked===false,'liked state is read from client and unlike updates are pushed');
            s.app.isOnline=false; subscribers[0]();
            const offlineBlocked=!pushes.at(-1).canLike && !cmd({command:'like',songId:'42'}).dispatched;
            s.app.isOnline=true; s.host={}; subscribers[0]();
            const signedOutBlocked=!pushes.at(-1).canLike;
            s.host={uid:7}; s.playing.resourceType='voice'; subscribers[0]();
            check(offlineBlocked && signedOutBlocked && !pushes.at(-1).canLike,'offline, signed-out and podcast episodes cannot be liked');
            """);
    }
}
