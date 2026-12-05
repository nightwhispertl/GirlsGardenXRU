"""Replace the content (and name) of an existing Google Drive file, keeping its ID and share link.

env: GDRIVE_SA_KEY (service-account JSON), GDRIVE_FILE_ID
usage: python drive_upload.py <file> <new_name>
"""
import json, os, sys, time
import requests
from google.oauth2 import service_account
from google.auth.transport.requests import Request

CHUNK = 32 * 1024 * 1024  # multiple of 256 KiB


def token():
    info = json.loads(os.environ["GDRIVE_SA_KEY"])
    cred = service_account.Credentials.from_service_account_info(info, scopes=["https://www.googleapis.com/auth/drive"])
    cred.refresh(Request())
    return cred.token


def main(path, name):
    fid = os.environ["GDRIVE_FILE_ID"]
    size = os.path.getsize(path)
    h = {"Authorization": "Bearer " + token()}
    # check access first: clear message if the file is not shared with the service account
    r = requests.get(f"https://www.googleapis.com/drive/v3/files/{fid}", params={"fields": "id,name,size,capabilities/canEdit", "supportsAllDrives": "true"}, headers=h)
    if r.status_code != 200:
        sys.exit(f"Drive: нет доступа к файлу {fid} ({r.status_code}): {r.text[:300]}\nПроверьте, что файл открыт служебному аккаунту с правами редактора.")
    meta = r.json()
    print(f"Drive file: {meta.get('name')} ({int(meta.get('size', 0))/1048576:.1f} MB), canEdit={meta.get('capabilities', {}).get('canEdit')}")
    if not meta.get("capabilities", {}).get("canEdit"):
        sys.exit("Drive: у служебного аккаунта нет права редактирования этого файла")

    r = requests.patch(
        f"https://www.googleapis.com/upload/drive/v3/files/{fid}",
        params={"uploadType": "resumable", "supportsAllDrives": "true"},
        headers={**h, "Content-Type": "application/json; charset=UTF-8", "X-Upload-Content-Type": "application/vnd.android.package-archive", "X-Upload-Content-Length": str(size)},
        data=json.dumps({"name": name}),
    )
    r.raise_for_status()
    url = r.headers["Location"]
    sent = 0
    with open(path, "rb") as f:
        while sent < size:
            chunk = f.read(CHUNK)
            end = sent + len(chunk) - 1
            for attempt in range(5):
                try:
                    rr = requests.put(url, data=chunk, headers={"Content-Range": f"bytes {sent}-{end}/{size}"}, timeout=600)
                    if rr.status_code in (200, 201, 308):
                        break
                    print("retry chunk", rr.status_code, rr.text[:200])
                except requests.RequestException as e:
                    print("retry chunk", e)
                time.sleep(5 * (attempt + 1))
            else:
                sys.exit("Drive: не удалось загрузить файл")
            sent = end + 1
            print(f"uploaded {sent/1048576:.0f}/{size/1048576:.0f} MB")
    print("Drive: файл обновлён:", rr.json().get("name"))


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2])
