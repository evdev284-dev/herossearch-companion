"""밴픽 도우미(HerosSearch Companion — exe HerosSearchCompanion.exe, 프로젝트 폴더 이름은 예전 BDraftCompanion 그대로) 폴더를 만든다 — 추천 페이지 · 영웅 · 맵 목록 · 초상 틀 · 칸 배치 · exe.

    python tools/b_draft_companion/build.py --me-toon <toon> [--home E:/hots/draft-companion] [--no-exe]

- 페이지: tools/b_draft_tool.py가 만드는 같은 HTML(page/index.html). 시제품 창(WebView2) 안에서 열리면 자동 읽기 모드다.
- 영웅 목록: 페이지 자료의 영웅(영문 키)을 hero_info.hero_id(초상 파일 이름)와 잇는다 → assets/heroes.json · maps.json.
- 초상 틀: 게임 파일의 밴픽 화면 초상(storm_ui_glues_draft_portrait_*)을 128 틀로 옮긴다 — 화면에 그려지는 그림 그대로라
  칸마다 고정 변환 하나로 대조한다(크기 · 위치 찾기 없음). 추출(패치마다 1회, 게임 폴더 읽기만):
    dotnet-heroes-data "C:/Program Files (x86)/Heroes of the Storm" -e herodata -i heroes --json -o E:/hots/game-portraits/<빌드>
  🔴 출력을 파일로 돌리면 진행 막대에서 죽는다(콘솔 핸들) — 콘솔 창에서 그대로 실행.
- 칸 배치 · 고정 조각: tools/b_draft_companion/assets/(layout.json · anchor_*.png — make_anchors.py로 만듦).
- 판 뒤 평가: postgame/postgame.py + config.json(메인 체크아웃 경로 · 내 toon · replays.db) — 앱이 리플레이가 생기면 부른다.
- exe: dotnet publish(한 파일, 런타임 포함 · 압축 — PC에는 WebView2 런타임만 있으면 된다).

공개판 배포 순서(데스크탑):
    1. python tools/b_draft_companion/build.py --public --home E:/hots/companion-public-build --no-exe
    2. python tools/b_draft_companion/publish.py pack --home E:/hots/companion-public-build [--latest-app X.Y.Z — 새 exe를 같이 낼 때만]
    3. python tools/b_draft_companion/publish.py seed                       (exe에 넣을 첫 자료)
    4. python tools/b_draft_companion/build.py --exe-only --home E:/hots/companion-release
    5. python tools/b_draft_companion/publish.py stage                      (미니PC로 보낼 폴더 + 보내고 적용할 명령 — docs/minipc-migration.md §11)
"""
import argparse
import base64
import hashlib
import json
import os
import re
import shutil
import sqlite3
import subprocess
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
sys.path.insert(0, os.path.join(ROOT, "tools"))
import b_draft_tool  # noqa: E402

CSPROJ = os.path.join(HERE, "BDraftCompanion", "BDraftCompanion.csproj")
DEFAULT_STATIC = (os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(ROOT))), "static")
                  if ".claude" in ROOT else os.path.join(ROOT, "static"))


GAME_PORTRAITS = "E:/hots/game-portraits"
# 게임 초상(180×212)을 128 틀에 넣는 배율. 화면 배율 = TEMPLATE_K × layout.fixed의 s
# (픽 0.6 × 1.5 = 0.9 · 밴 0.6 × 0.7333 = 0.44 — 저장 화면 두 판에서 맞춘 값)
TEMPLATE_K = 0.6


def game_portrait_dir(path):
    """빌드 번호 폴더(images/heroportraits + json/herodata_*.json)를 고른다."""
    if os.path.isdir(os.path.join(path, "images")):
        return path
    builds = sorted((d for d in os.listdir(path) if d.isdigit()), key=int)
    if not builds:
        raise SystemExit(f"게임 초상 추출 폴더 없음: {path} — build.py 머리말의 추출 명령으로 먼저 뽑을 것")
    return os.path.join(path, builds[-1])


def write_templates(heroes, gp, out_dir):
    """영웅마다 게임 밴픽 초상(storm_ui_glues_draft_portrait_*)을 128×128 투명 틀 가운데에 TEMPLATE_K로 넣는다.
    틀 대응은 herodata의 portraits.draftScreen(키 = hero_info.hero_id). 없는 영웅 목록을 돌려준다."""
    from PIL import Image

    jpath = next(os.path.join(gp, "json", f) for f in os.listdir(os.path.join(gp, "json")) if f.startswith("herodata_"))
    data = json.load(open(jpath, encoding="utf-8"))
    img_dir = os.path.join(gp, "images", "heroportraits")
    for f in os.listdir(out_dir):
        if f.endswith(".png"):
            os.remove(os.path.join(out_dir, f))
    missing = []
    for h in heroes:
        name = data.get(h["id"], {}).get("portraits", {}).get("draftScreen")
        src = os.path.join(img_dir, name) if name else None
        if not src or not os.path.isfile(src):
            missing.append(h["id"])
            continue
        im = Image.open(src).convert("RGBA")
        im = im.resize((round(im.width * TEMPLATE_K), round(im.height * TEMPLATE_K)), Image.LANCZOS)
        canvas = Image.new("RGBA", (128, 128), (0, 0, 0, 0))
        canvas.alpha_composite(im, (round(64 - im.width / 2), round(64 - im.height / 2)))
        canvas.save(os.path.join(out_dir, h["id"] + ".png"))
    return missing


HEAD = '<!doctype html>\n<html lang="ko">\n<meta charset="utf-8">\n<meta name="viewport" content="width=device-width, initial-scale=1">\n'


def content_security_policy(html):
    """앱 창 안 페이지의 CSP — 실행되는 인라인 스크립트는 빌드 때의 해시만(이름 같은 서버 문자열에 스크립트가 섞여 와도 실행 안 됨).
    네트워크는 사이트 API · 웹폰트만, 폼 전송 · base 바꾸기 · 플러그인은 없음. 앱(RecommenderWindow.Harden)의 허용 목록과 같은 범위."""
    hashes = []
    for m in re.finditer(r"<script(\s[^>]*)?>(.*?)</script>", html, re.S):
        attrs = m.group(1) or ""
        if "src=" in attrs or "application/json" in attrs:
            continue
        hashes.append("'sha256-" + base64.b64encode(hashlib.sha256(m.group(2).encode("utf-8")).digest()).decode("ascii") + "'")
    return ("default-src 'none'; script-src " + " ".join(hashes) + "; style-src 'unsafe-inline' https://fonts.googleapis.com; "
            "font-src https://fonts.gstatic.com; img-src 'self' data: blob:; connect-src https://hots.herossearch.com; "
            "base-uri 'none'; form-action 'none'; object-src 'none'")


TALENT_ICON_PX = 48     # 페이지에서 34px로 보인다 — 배율 1.4 화면까지 또렷하게
TALENT_ICON_COLS = 32
TALENT_ICON_FILE = "talent-icons.webp"


def write_talent_icons(D, static_dir, page_dir):
    """조합 판정 '내 영웅'의 특성 아이콘을 한 장(page/talent-icons.webp, 48px 칸 · 한 줄 32칸)에 모은다.
    칸 순서 = D.talentMeta.icons(페이지의 ic 번호). 원본 = 사이트 static/icons/abilities/<이름>. 원본이 없는 칸은 비워 둔다.
    한 장인 까닭: 앱은 묶음 파일을 하나씩 받는데 사이트는 분당 600개까지만 내준다(아이콘 수백 개면 갱신이 막힌다).
    (그린 수, 원본 없는 이름)을 돌려준다."""
    from PIL import Image
    names = (D.get("talentMeta") or {}).get("icons") or []
    dst = os.path.join(page_dir, TALENT_ICON_FILE)
    for name in os.listdir(page_dir):          # 예전 방식(아이콘마다 한 파일)의 남은 것
        if name.endswith(".webp") and name != TALENT_ICON_FILE:
            os.remove(os.path.join(page_dir, name))
    if not names:
        if os.path.isfile(dst):
            os.remove(dst)
        return 0, []
    px, cols = TALENT_ICON_PX, TALENT_ICON_COLS
    rows = (len(names) + cols - 1) // cols
    sheet = Image.new("RGBA", (cols * px, rows * px), (0, 0, 0, 0))
    missing = []
    for i, ic in enumerate(names):
        src = os.path.join(static_dir, "icons", "abilities", ic)
        if not os.path.isfile(src):
            missing.append(ic)
            continue
        im = Image.open(src).convert("RGBA").resize((px, px), Image.LANCZOS)
        sheet.paste(im, ((i % cols) * px, (i // cols) * px))
    sheet.save(dst, "WEBP", quality=85, method=6)
    print(f"특성 아이콘 {len(names) - len(missing)}개 → {dst} ({os.path.getsize(dst) / 1e6:.2f} MB)"
          + (f" (원본 없음 {len(missing)}: {missing[:5]})" if missing else ""))
    return len(names) - len(missing), missing


def ensure_utf8_head(path):
    """b_draft_tool의 HTML은 게시용 조각(<title>부터)이라 인코딩 선언이 없다. WebView2 가상 호스트는 charset 없이
    보내므로 그대로면 시스템 코드 페이지(CP949)로 읽혀 한글이 깨진다 → 문서 머리(+ CSP)를 붙인다."""
    with open(path, encoding="utf-8") as f:
        html = f.read()
    if "<meta charset" in html[:2000].lower():
        return
    csp = f'<meta http-equiv="Content-Security-Policy" content="{content_security_policy(html)}">\n'
    with open(path, "w", encoding="utf-8", newline="") as f:
        f.write(HEAD + csp + html)


# 추천 모형에는 없지만 밴픽 화면에는 나오는 영웅(hero_info.hero_id) — 판독(초상 틀 · 이름)에만 넣는다.
# 페이지는 이 영문 키를 밴 칸에서만 받는다(b_draft_tool.html의 EXTRA_BAN과 같은 목록).
# 목록은 assets/heroes.json이 아니라 heroes_extra.json에 따로 쓴다 — 같은 묶음을 받는 1.0.2 이하 앱은 읽은 글자가 이름을 품기만 하면
# 그 영웅으로 보아서, 한 글자 이름(초 · 갈)이 heroes.json에 들면 '갈아타스'(잘아타스를 잘못 읽은 글자)가 갈이 된다.
READ_ONLY_HEROES = ("Cho", "Gall")


def hero_rows(page_heroes, replays_db):
    """페이지 영웅(en) → [(hero_id, en, ko)] · 판독 전용 영웅(READ_ONLY_HEROES) 목록 · hero_info에 없는 페이지 영웅."""
    con = sqlite3.connect(f"file:{replays_db}?mode=ro", uri=True)
    try:
        info = {hid: (en, ko) for hid, en, ko in con.execute("SELECT hero_id, name_en, name_ko FROM hero_info")}
    finally:
        con.close()
    by_en = {en: hid for hid, (en, _ko) in info.items()}
    rows, missing = [], []
    for h in page_heroes:
        hid = by_en.get(h["en"])
        if hid:
            rows.append({"id": hid, "en": h["en"], "ko": h["ko"]})
        else:
            missing.append(h["en"])
    have = {r["id"] for r in rows}
    extra = [{"id": hid, "en": info[hid][0], "ko": info[hid][1]} for hid in READ_ONLY_HEROES if hid in info and hid not in have]
    return rows, extra, missing


REPLAY_STAMP = re.compile(r"^(\d{4}-\d{2}-\d{2}) (\d{2})\.(\d{2})\.(\d{2}) ")


def recent_my_games(toon, replays_db):
    """DB 사본 뒤에 이 컴퓨터에 쌓인 내 리플레이(등급전 · 빠른 대전)를 읽어 [{hero, won, start}]를 낸다 → 내 기록을 지금까지로 맞춘다.
    파일 이름의 시각이 DB에 든 내 마지막 판보다 뒤인 것만 읽는다(한 판 0.3초쯤). 못 읽은 파일 수도 함께 돌려준다."""
    import glob

    con = sqlite3.connect(f"file:{replays_db}?mode=ro", uri=True)
    try:
        last = con.execute("""SELECT MAX(r.game_start_local) FROM players p JOIN replays r ON r.id = p.replay_id
                              WHERE p.toon_id = ?""", (toon,)).fetchone()[0] or ""
    finally:
        con.close()
    sys.path.insert(0, ROOT)
    import analytics

    pattern = os.path.join(os.path.expanduser("~"), "Documents", "Heroes of the Storm", "Accounts", "*", "*", "Replays", "Multiplayer", "*.StormReplay")
    games, failed = [], 0
    for path in sorted(glob.glob(pattern)):
        mt = REPLAY_STAMP.match(os.path.basename(path))
        if not mt:
            continue
        stamp = f"{mt.group(1)} {mt.group(2)}:{mt.group(3)}:{mt.group(4)}"
        if stamp <= last:
            continue
        try:
            r = analytics.parse_replay(open(path, "rb").read())
        except Exception:  # noqa: BLE001 — 깨진 리플레이 한 판 때문에 만들기를 멈추지 않는다
            failed += 1
            continue
        me = next((p for p in r.get("players", []) if p.get("toonId") == toon), None)
        if me is None or r.get("gameType") not in ("등급전", "빠른 대전"):
            continue
        games.append({"hero": me["hero"], "won": me.get("result") == 1, "start": r.get("gameStartLocal") or stamp})
    return games, failed


SEED_ZIP = os.path.join(HERE, "seed", "seed.zip")


def publish_exe(out_dir):
    """exe 한 파일(.NET 10 SDK로 빌드, 런타임 포함 · 압축 — 받은 사람 PC에 .NET이 없어도 켜짐, 관리자 권한 불필요). WebView2 런타임만 PC에 있어야 한다.
    seed/seed.zip(publish.py seed)이 있으면 첫 자료로 exe에 들어간다 — 공개판 배포 전에 지금 묶음으로 다시 만들 것."""
    if os.path.isfile(SEED_ZIP):
        print(f"첫 자료 넣음: {SEED_ZIP} ({os.path.getsize(SEED_ZIP) / 1e6:.1f} MB)")
    else:
        print("첫 자료 없음(seed/seed.zip) — 첫 실행에 서버가 안 되면 추천이 돌지 않는다(운영자 본인판은 무관)")
    subprocess.run(["dotnet", "publish", CSPROJ, "-c", "Release", "-r", "win-x64", "--self-contained", "true",
                    "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true", "-p:EnableCompressionInSingleFile=true",
                    "-p:DebugType=none", "-o", out_dir, "-nologo", "-v", "q"], check=True)
    exe = os.path.join(out_dir, "HerosSearchCompanion.exe")
    h = hashlib.sha256(open(exe, "rb").read()).hexdigest()
    print(f"exe {os.path.getsize(exe) / 1e6:.1f} MB · sha256 {h} → {exe}")


def main(argv=None):
    for s in (sys.stdout, sys.stderr):
        try:
            s.reconfigure(encoding="utf-8")
        except Exception:
            pass
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--me-toon", type=int, default=0)
    ap.add_argument("--home", default="E:/hots/draft-companion")
    ap.add_argument("--replays-db", default="D:/hots/replays.db")
    ap.add_argument("--static", default=DEFAULT_STATIC)
    ap.add_argument("--game-portraits", default=GAME_PORTRAITS,
                    help="HDP 추출 폴더(빌드 번호 폴더 또는 그 부모 — 부모면 가장 큰 빌드)")
    ap.add_argument("--no-exe", action="store_true", help="exe는 빼고 페이지 · 자료만 다시 만든다")
    ap.add_argument("--exe-only", action="store_true",
                    help="exe만 --home에 만든다(공개판 배포용 — 첫 자료 seed/seed.zip이 있으면 exe에 들어감)")
    ap.add_argument("--public", action="store_true",
                    help="공개판 자료(원격 묶음용, publish.py pack) — 내 기록 · Heroes Profile 수치 · 채팅 번역 · 판 뒤 평가를 뺀다")
    a = ap.parse_args(argv)
    if a.public and a.me_toon:
        raise SystemExit("--public에는 --me-toon을 줄 수 없음")
    home = os.path.abspath(a.home)
    if a.exe_only:
        os.makedirs(home, exist_ok=True)
        publish_exe(home)
        return 0
    assets = os.path.join(home, "assets")
    portraits = os.path.join(home, "portraits")
    for d in (assets, portraits, os.path.join(home, "page")):
        os.makedirs(d, exist_ok=True)

    with tempfile.TemporaryDirectory() as tmp:
        data_path = os.path.join(tmp, "data.json")
        extra = []
        if a.me_toon:
            games, failed = recent_my_games(a.me_toon, a.replays_db)
            extra_path = os.path.join(tmp, "mine_extra.json")
            json.dump(games, open(extra_path, "w", encoding="utf-8"), ensure_ascii=False)
            extra = ["--mine-extra", extra_path]
            print(f"내 기록에 DB 사본 뒤 {len(games)}판을 더함(못 읽은 리플레이 {failed})")
        rc = b_draft_tool.main(["--me-toon", str(a.me_toon), "--replays-db", a.replays_db, "--static", a.static,
                                "--out", os.path.join(home, "page", "index.html"), "--data-out", data_path] + extra
                               + (["--hp-base", "", "--hp-pairs", "", "--hp-comps", "", "--public"] if a.public else []))
        if rc:
            return rc
        D = json.load(open(data_path, encoding="utf-8"))
    ensure_utf8_head(os.path.join(home, "page", "index.html"))

    n_icons, no_icon = write_talent_icons(D, a.static, os.path.join(home, "page"))

    heroes, extra, missing = hero_rows(D["heroes"], a.replays_db)
    json.dump(heroes, open(os.path.join(assets, "heroes.json"), "w", encoding="utf-8"), ensure_ascii=False, indent=0)
    json.dump(extra, open(os.path.join(assets, "heroes_extra.json"), "w", encoding="utf-8"), ensure_ascii=False, indent=0)
    heroes = heroes + extra
    json.dump(D["maps"], open(os.path.join(assets, "maps.json"), "w", encoding="utf-8"), ensure_ascii=False, indent=0)
    for name in os.listdir(os.path.join(HERE, "assets")):
        shutil.copy2(os.path.join(HERE, "assets", name), os.path.join(assets, name))

    # 채팅 번역 곁 프로그램의 코드 · 안내문 · 용어집(모델 · 실행 파일 · 패키지는 translator/setup.py가 한 번 받는다)
    if not a.public:
        translator = os.path.join(home, "translator")
        os.makedirs(translator, exist_ok=True)
        for name in os.listdir(os.path.join(HERE, "translator")):
            if name.endswith((".py", ".txt", ".json")):
                shutil.copy2(os.path.join(HERE, "translator", name), os.path.join(translator, name))

    # 판 뒤 평가(postgame/postgame.py) — 리플레이 파서 · 지표 분포는 메인 체크아웃 코드(analytics · match_detail)를 읽기만 한다
    if a.me_toon:
        pg = os.path.join(home, "postgame")
        os.makedirs(pg, exist_ok=True)
        shutil.copy2(os.path.join(HERE, "postgame", "postgame.py"), os.path.join(pg, "postgame.py"))
        main_root = os.path.dirname(os.path.dirname(os.path.dirname(ROOT))) if ".claude" in ROOT else ROOT
        json.dump({"root": main_root, "toon": a.me_toon, "replays_db": a.replays_db},
                  open(os.path.join(pg, "config.json"), "w", encoding="utf-8"), ensure_ascii=False, indent=1)

    no_file = write_templates(heroes, game_portrait_dir(a.game_portraits), portraits)

    if not a.no_exe:
        publish_exe(home)

    print(f"영웅 {len(heroes)}(hero_info 없음 {len(missing)}: {missing}) · 초상 {len(heroes) - len(no_file)}(파일 없음 {no_file}) · "
          f"맵 {len(D['maps'])} → {home}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
