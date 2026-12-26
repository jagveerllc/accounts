import { DOCUMENT, Injectable, inject } from '@angular/core';

/** What Accounts takes: a square JPEG of this many pixels and bytes. */
export const PICTURE_SIDE = 256;
export const PICTURE_MAX_BYTES = 60 * 1024;

/** Makes the profile picture from any picture the browser can read: its middle, as a small JPEG. */
@Injectable({ providedIn: 'root' })
export class PictureEditor {
  private readonly document = inject(DOCUMENT);

  /** The JPEG in base64; fails when it isn't a picture. Drawing it again also drops what cameras add, such as the place. */
  async square(file: Blob): Promise<string> {
    const picture = await createImageBitmap(file);
    const canvas = this.document.createElement('canvas');
    canvas.width = canvas.height = PICTURE_SIDE;
    const context = canvas.getContext('2d')!;
    // JPEG has no transparency: without this it turns black.
    context.fillStyle = '#fff';
    context.fillRect(0, 0, PICTURE_SIDE, PICTURE_SIDE);
    context.imageSmoothingQuality = 'high';
    const side = Math.min(picture.width, picture.height);
    context.drawImage(
      picture,
      (picture.width - side) / 2,
      (picture.height - side) / 2,
      side,
      side,
      0,
      0,
      PICTURE_SIDE,
      PICTURE_SIDE
    );
    picture.close();
    let jpeg = '';
    for (let quality = 0.9; quality > 0.2; quality -= 0.2) {
      jpeg = canvas.toDataURL('image/jpeg', quality).split(',')[1];
      if ((jpeg.length * 3) / 4 <= PICTURE_MAX_BYTES) break;
    }
    return jpeg;
  }
}
